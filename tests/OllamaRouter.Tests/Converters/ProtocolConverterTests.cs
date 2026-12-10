using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaRouter.Converters;

namespace OllamaRouter.Tests.Converters;

public partial class ProtocolConverterTests
{
    /// <summary>Tiny valid 1x1 transparent PNG.</summary>
    public const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    public static async ValueTask<(IList<ChatMessage> Messages, ChatOptions Options, string ModelName)> ParseAsync(
        IChatRequestConverter converter,
        string json)
    {
        var body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await converter.ParseChatRequestAsync(body, CancellationToken.None);
    }

    public static async Task<string> DrainPipeAsync(Pipe pipe)
    {
        var output = new StringBuilder();
        while (true)
        {
            var result = await pipe.Reader.ReadAsync(CancellationToken.None);
            foreach (var segment in result.Buffer)
            {
                output.Append(Encoding.UTF8.GetString(segment.Span));
            }

            if (result.IsCompleted)
            {
                break;
            }

            pipe.Reader.AdvanceTo(result.Buffer.End);
        }

        return output.ToString();
    }

    public static async Task<string> CaptureStreamAsync(
        Func<Stream, CancellationToken, ValueTask> write)
    {
        using var stream = new MemoryStream();
        await write(stream, CancellationToken.None);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static async Task<string> CapturePipeAsync(
        Func<PipeWriter, ValueTask> write)
    {
        var pipe = new Pipe();
        var drain = DrainPipeAsync(pipe);
        await write(pipe.Writer);
        await pipe.Writer.CompleteAsync();
        return await drain;
    }


    private static string NormalizeTimestamp(string json)
        => System.Text.RegularExpressions.Regex.Replace(
            json,
            @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z",
            "TIMESTAMP");
}

public partial class ProtocolConverterTests
{
    public class ProtocolConverterJsonHelpersTests
    {
        [Theory]
        [InlineData(null, "stop")]
        [InlineData("stop", "stop")]
        [InlineData("length", "length")]
        [InlineData("tool_calls", "tool_calls")]
        [InlineData("content_filter", "content_filter")]
        [InlineData("MyCustomReason", "mycustomreason")]
        public void ToWireFinishReason_MapsToWireLiterals(string? reason, string expected)
        {
            ChatFinishReason? value = reason is null ? null : new ChatFinishReason(reason);
            Assert.Equal(expected, ProtocolConverterJsonHelpers.ToWireFinishReason(value));
        }

        [Fact]
        public void JsonToDictionary_ConvertsPrimitivesRecursively()
        {
            using var doc = JsonDocument.Parse("{\"a\":1,\"b\":1.5,\"c\":\"x\",\"d\":true,\"e\":null,\"f\":[1,\"two\"],\"g\":{\"h\":2}}");
            var dict = ProtocolConverterJsonHelpers.JsonToDictionary(doc.RootElement);

            Assert.Equal(7, dict.Count);
            Assert.Equal(1L, dict["a"]);
            Assert.Equal(1.5, (double)dict["b"]!);
            Assert.Equal("x", dict["c"]);
            Assert.Equal(true, dict["d"]);
            Assert.Null(dict["e"]);
            var array = Assert.IsType<List<object?>>(dict["f"]!);
            Assert.Equal(new object?[] { 1L, "two" }, array);
            var nested = Assert.IsType<Dictionary<string, object?>>(dict["g"]!);
            Assert.Equal(2L, nested["h"]);
        }

        [Fact]
        public void JsonToDictionary_NonObjectYieldsEmptyDictionary()
        {
            using var doc = JsonDocument.Parse("[1,2]");
            Assert.Empty(ProtocolConverterJsonHelpers.JsonToDictionary(doc.RootElement));
        }

        [Fact]
        public void Base64ToImageDataContent_DecodesToPngDataContent()
        {
            var content = ProtocolConverterJsonHelpers.Base64ToImageDataContent(TinyPngBase64);
            Assert.Equal("image/png", content.MediaType);
            Assert.Equal(Convert.FromBase64String(TinyPngBase64), content.Data.ToArray());
        }

        [Fact]
        public void Base64ToImageDataContent_InvalidBase64ThrowsFormatException()
        {
            Assert.Throws<FormatException>(() => ProtocolConverterJsonHelpers.Base64ToImageDataContent("not-base64!"));
        }

        [Fact]
        public void ExtractAssistantText_UsesLastAssistantMessageTextContents()
        {
            var response = new ChatResponse
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant, new AIContent[] { new TextContent("first "), new TextContent("answer") }),
                    new ChatMessage(ChatRole.User, "question"),
                ],
            };

            // The LAST assistant message is the first one here; its TextContent texts concatenate.
            Assert.Equal("first answer", ProtocolConverterJsonHelpers.ExtractAssistantText(response));

            var noAssistant = new ChatResponse { Messages = [new ChatMessage(ChatRole.User, "q")] };
            Assert.Equal(string.Empty, ProtocolConverterJsonHelpers.ExtractAssistantText(noAssistant));
        }
    }

    public class OllamaChatRequestParserTests
    {
        private readonly OllamaChatRequestParser _parser = new();

        [Fact]
        public async Task MultiTurnChat_RolesMapOneToOne_ContentsPreservedInOrder()
        {
            var (messages, _, modelName) = await ParseAsync(_parser, """
            {
              "model": "llama3",
              "messages": [
                {"role": "system", "content": "be terse"},
                {"role": "user", "content": "hi"},
                {"role": "assistant", "content": "hello"},
                {"role": "tool", "tool_name": "get_weather", "content": "sunny"}
              ]
            }
            """);

            Assert.Equal("llama3", modelName);
            Assert.Equal(4, messages.Count);
            Assert.Equal(ChatRole.System, messages[0].Role);
            Assert.Equal(ChatRole.User, messages[1].Role);
            Assert.Equal(ChatRole.Assistant, messages[2].Role);
            Assert.Equal(ChatRole.Tool, messages[3].Role);
            Assert.Equal("be terse", messages[0].Text);
            Assert.Equal("hi", messages[1].Text);
            Assert.Equal("hello", messages[2].Text);

            var result = Assert.IsType<FunctionResultContent>(Assert.Single(messages[3].Contents));
            Assert.Equal("get_weather", result.CallId);
            Assert.Equal("sunny", result.Result);
        }

        [Fact]
        public async Task UnknownRoleLiteral_BecomesCustomChatRole_WithoutThrowing()
        {
            var (messages, _, _) = await ParseAsync(_parser, """
            {"messages": [{"role": "narrator", "content": "once upon a time"}]}
            """);

            var message = Assert.Single(messages);
            Assert.Equal(new ChatRole("narrator"), message.Role);
        }

        [Fact]
        public async Task ChatImage_BecomesPngDataContent_TextFirst()
        {
            string body = """
            {"messages": [{"role": "user", "content": "look", "images": ["__IMG__"]}]}
            """.Replace("__IMG__", TinyPngBase64);
            var (messages, _, _) = await ParseAsync(_parser, body);

            var contents = Assert.Single(messages).Contents;
            Assert.Equal(2, contents.Count);
            Assert.Equal("look", Assert.IsType<TextContent>(contents[0]).Text);
            var image = Assert.IsType<DataContent>(contents[1]);
            Assert.Equal("image/png", image.MediaType);
            Assert.Equal(Convert.FromBase64String(TinyPngBase64), image.Data.ToArray());
        }

        [Fact]
        public async Task ChatToolCall_WithObjectArguments_BecomesFunctionCallContent()
        {
            var (messages, _, _) = await ParseAsync(_parser, """
            {
              "messages": [
                {"role": "assistant", "content": "", "tool_calls": [
                  {"function": {"name": "get_weather", "arguments": {"city": "Tokyo", "days": 3, "precise": 1.5, "ok": true}}}
                ]}
              ]
            }
            """);

            var message = Assert.Single(messages);
            Assert.Equal(ChatRole.Assistant, message.Role);
            var call = Assert.IsType<FunctionCallContent>(Assert.Single(message.Contents));
            Assert.Equal("get_weather", call.Name);
            Assert.False(string.IsNullOrEmpty(call.CallId)); // synthesized id
            Assert.Equal("Tokyo", call.Arguments!["city"]);
            Assert.Equal(3L, call.Arguments["days"]);
            Assert.Equal(1.5, (double)call.Arguments["precise"]!);
            Assert.Equal(true, call.Arguments["ok"]);
        }

        [Fact]
        public async Task Options_MapToCanonicalChatOptions_AndFullDictionaryPassesThrough()
        {
            var (_, options, _) = await ParseAsync(_parser, """
            {
              "model": "m",
              "options": {
                "temperature": 0.7,
                "top_p": 0.9,
                "top_k": 42,
                "num_predict": 128,
                "stop": ["\n", "END"],
                "seed": 7,
                "num_ctx": 4096,
                "repeat_penalty": 1.1,
                "stream": true,
                "keep_alive": "10m",
                "format": "json",
                "template": "{{ .Prompt }}"
              }
            }
            """);

            Assert.Equal(0.7f, options.Temperature);
            Assert.Equal(0.9f, options.TopP);
            Assert.Equal(42, options.TopK);
            Assert.Equal(128, options.MaxOutputTokens);
            Assert.Equal(new[] { "\n", "END" }, options.StopSequences);
            Assert.Equal(7L, options.Seed);

            // Entire options dictionary preserved (values are JsonElements) for downstream dispatch.
            var numCtx = Assert.IsType<JsonElement>(options.AdditionalProperties!["num_ctx"]);
            Assert.Equal(4096, numCtx.GetInt32());
            var keepAlive = Assert.IsType<JsonElement>(options.AdditionalProperties!["keep_alive"]);
            Assert.Equal("10m", keepAlive.GetString());
            Assert.Equal(12, options.AdditionalProperties!.Count);
        }

        [Fact]
        public async Task Generate_PromptAndSystem_YieldsSystemThenUser()
        {
            var (messages, _, modelName) = await ParseAsync(_parser, """
            {"model": "gen-model", "prompt": "write a poem", "system": "you are a poet"}
            """);

            Assert.Equal("gen-model", modelName);
            Assert.Equal(2, messages.Count);
            Assert.Equal(ChatRole.System, messages[0].Role);
            Assert.Equal("you are a poet", messages[0].Text);
            Assert.Equal(ChatRole.User, messages[1].Role);
            Assert.Equal("write a poem", messages[1].Text);
        }

        [Fact]
        public async Task Generate_SystemAsStringArray_YieldsMultipleSystemMessages()
        {
            var (messages, _, _) = await ParseAsync(_parser, """
            {"prompt": "p", "system": ["rule one", "rule two"]}
            """);

            Assert.Equal(3, messages.Count);
            Assert.Equal(ChatRole.System, messages[0].Role);
            Assert.Equal("rule one", messages[0].Text);
            Assert.Equal(ChatRole.System, messages[1].Role);
            Assert.Equal("rule two", messages[1].Text);
            Assert.Equal(ChatRole.User, messages[2].Role);
        }

        [Fact]
        public async Task Generate_Images_AppendedToUserMessage()
        {
            string body = """
            {"prompt": "describe", "images": ["__IMG__"]}
            """.Replace("__IMG__", TinyPngBase64);
            var (messages, _, _) = await ParseAsync(_parser, body);

            var contents = Assert.Single(messages).Contents;
            Assert.Equal(2, contents.Count);
            Assert.Equal("describe", Assert.IsType<TextContent>(contents[0]).Text);
            Assert.IsType<DataContent>(contents[1]);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"model\":\"m\"}")]
        public async Task KeepAlivePings_ParseCleanly_WithZeroMessages(string body)
        {
            var (messages, _, modelName) = await ParseAsync(_parser, body);
            Assert.Empty(messages);
            Assert.Equal(body == "{}" ? string.Empty : "m", modelName);
        }

        [Fact]
        public async Task LegacyNameAlias_IsHonored()
        {
            var (_, _, modelName) = await ParseAsync(_parser, "{\"name\":\"legacy-model\",\"prompt\":\"x\"}");
            Assert.Equal("legacy-model", modelName);
        }

        [Fact]
        public async Task StopAsSingleString_BecomesSingleSequence()
        {
            var (_, options, _) = await ParseAsync(_parser, "{\"options\":{\"stop\":\"END\"}}");
            Assert.Equal(new[] { "END" }, options.StopSequences);
        }

        [Fact]
        public async Task MalformedJson_ThrowsJsonException()
        {
            await Assert.ThrowsAsync<JsonException>(async () => await ParseAsync(_parser, "not json"));
        }

        [Fact]
        public async Task EmptyBody_ThrowsJsonException()
        {
            await Assert.ThrowsAsync<JsonException>(async () => await ParseAsync(_parser, ""));
        }
    }

    public class OpenAiChatRequestParserTests
    {
        private readonly OpenAIChatRequestParser _parser = new();

        [Fact]
        public async Task MultiTurnChat_DeveloperMapsToSystem_ToolCarriesCallId()
        {
            var (messages, _, modelName) = await ParseAsync(_parser, """
            {
              "model": "gpt-x",
              "messages": [
                {"role": "developer", "name": "sys", "content": "be brief"},
                {"role": "user", "content": "weather in tokyo?"},
                {"role": "assistant", "content": null, "tool_calls": [
                  {"id": "call_1", "function": {"name": "get_weather", "arguments": "{\"city\":\"Tokyo\"}"}}
                ]},
                {"role": "tool", "tool_call_id": "call_1", "content": "sunny"}
              ]
            }
            """);

            Assert.Equal("gpt-x", modelName);
            Assert.Equal(4, messages.Count);

            var developer = messages[0];
            Assert.Equal(ChatRole.System, developer.Role);
            Assert.Equal("sys", developer.AuthorName);
            Assert.Equal("be brief", developer.Text);

            var assistant = messages[2];
            var call = Assert.IsType<FunctionCallContent>(Assert.Single(assistant.Contents));
            Assert.Equal("call_1", call.CallId);
            Assert.Equal("get_weather", call.Name);
            Assert.Equal("Tokyo", call.Arguments!["city"]);

            var tool = messages[3];
            Assert.Equal(ChatRole.Tool, tool.Role);
            var result = Assert.IsType<FunctionResultContent>(Assert.Single(tool.Contents));
            Assert.Equal("call_1", result.CallId);
            Assert.Equal("sunny", result.Result);
        }

        [Fact]
        public async Task AssistantToolCall_InvalidArgumentString_YieldsEmptyDictionary_WithoutThrowing()
        {
            var (messages, _, _) = await ParseAsync(_parser, """
            {"messages": [
              {"role": "assistant", "tool_calls": [
                {"id": "c1", "function": {"name": "f", "arguments": "not-json"}},
                {"id": "c2", "function": {"name": "g", "arguments": ""}},
                {"id": "c3", "function": {"name": "h"}}
              ]}
            ]}
            """);

            var calls = Assert.Single(messages).Contents.OfType<FunctionCallContent>().ToList();
            Assert.Equal(3, calls.Count);
            Assert.Empty(calls[0].Arguments!);
            Assert.Empty(calls[1].Arguments!);
            Assert.Empty(calls[2].Arguments!);
        }

        [Fact]
        public async Task MultimodalContentParts_MapToTextDataAndUriContents()
        {
            string body = """
            {"messages": [
              {"role": "user", "content": [
                {"type": "text", "text": "what is this?"},
                {"type": "image_url", "image_url": {"url": "data:image/png;base64,__IMG__"}},
                {"type": "image_url", "image_url": {"url": "https://example.com/cat.png"}}
              ]}
            ]}
            """.Replace("__IMG__", TinyPngBase64);
            var (messages, _, _) = await ParseAsync(_parser, body);

            var contents = Assert.Single(messages).Contents;
            Assert.Equal(3, contents.Count);
            Assert.Equal("what is this?", Assert.IsType<TextContent>(contents[0]).Text);

            var data = Assert.IsType<DataContent>(contents[1]);
            Assert.Equal("image/png", data.MediaType);
            Assert.Equal(Convert.FromBase64String(TinyPngBase64), data.Data.ToArray());

            var uri = Assert.IsType<UriContent>(contents[2]);
            Assert.Equal(new Uri("https://example.com/cat.png"), uri.Uri);
        }

        [Fact]
        public async Task ReasoningContent_BecomesTextReasoningContent()
        {
            var (messages, _, _) = await ParseAsync(_parser, """
            {"messages": [
              {"role": "assistant", "content": "the answer is 42", "reasoning_content": "thinking..."}
            ]}
            """);

            var contents = Assert.Single(messages).Contents;
            Assert.Equal(2, contents.Count);
            Assert.Equal("thinking...", Assert.IsType<TextReasoningContent>(contents[0]).Text);
            Assert.Equal("the answer is 42", Assert.IsType<TextContent>(contents[1]).Text);
        }

        [Fact]
        public async Task Options_MapToCanonicalChatOptions()
        {
            var (_, options, _) = await ParseAsync(_parser, """
            {
              "temperature": 0.2,
              "top_p": 0.8,
              "max_completion_tokens": 100,
              "max_tokens": 50,
              "stop": "END",
              "seed": 99,
              "frequency_penalty": 0.5,
              "presence_penalty": 0.25,
              "top_k": 7,
              "response_format": {"type": "json_object"}
            }
            """);

            Assert.Equal(0.2f, options.Temperature);
            Assert.Equal(0.8f, options.TopP);
            Assert.Equal(100, options.MaxOutputTokens); // max_completion_tokens preferred
            Assert.Equal(new[] { "END" }, options.StopSequences);
            Assert.Equal(99L, options.Seed);
            Assert.Equal(0.5f, options.FrequencyPenalty);
            Assert.Equal(0.25f, options.PresencePenalty);
            Assert.Equal(7, options.TopK);
            Assert.IsType<ChatResponseFormatJson>(options.ResponseFormat);
        }

        [Fact]
        public async Task MaxTokens_Alone_FallsBackToMaxOutputTokens_AndStopArraySupported()
        {
            var (_, options, _) = await ParseAsync(_parser, """
            {"max_tokens": 50, "stop": ["a", "b"], "response_format": {"type": "text"}}
            """);

            Assert.Equal(50, options.MaxOutputTokens);
            Assert.Equal(new[] { "a", "b" }, options.StopSequences);
            Assert.IsType<ChatResponseFormatText>(options.ResponseFormat);
        }

        [Fact]
        public async Task LegacyCompletionsPrompt_YieldsSingleUserMessage()
        {
            var (messages, _, modelName) = await ParseAsync(_parser, """
            {"model": "gpt-4", "prompt": "legacy prompt", "n": 2, "stream": true, "user": "u1"}
            """);

            Assert.Equal("gpt-4", modelName);
            var message = Assert.Single(messages);
            Assert.Equal(ChatRole.User, message.Role);
            Assert.Equal("legacy prompt", message.Text);
            }

            [Fact]
            public async Task MalformedJson_ThrowsJsonException()
            {
            await Assert.ThrowsAsync<JsonException>(async () => await ParseAsync(_parser, "not json"));
            }
            }

            public class OllamaNdjsonResponseEncoderTests
    {
        private readonly OllamaNdjsonResponseEncoder _encoder = new();

        [Fact]
        public void ContentType_IsNdjson() => Assert.Equal("application/x-ndjson", _encoder.ContentType);

        [Fact]
        public async Task StreamChunk_ProducesExactFrameShape()
        {
            var json = await CapturePipeAsync(writer => _encoder.WriteStreamChunkAsync(
                writer, new ChatResponseUpdate(ChatRole.Assistant, "hi there"), "m1", CancellationToken.None));

            var expected = """
                {"model":"m1","created_at":"TIMESTAMP","message":{"role":"assistant","content":"hi there"},"done":false}
                """ + "\n";
            Assert.Equal(expected, NormalizeTimestamp(json));
        }

        [Fact]
        public async Task StreamChunk_EscapesSpecialContent_RoundTrippingByteIdentically()
        {
            const string content = "He said \"hi\"\n\té🚀\\back";
            var raw = await CapturePipeAsync(writer => _encoder.WriteStreamChunkAsync(
                writer, new ChatResponseUpdate(null, content), "m", CancellationToken.None));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal(content, root.GetProperty("message").GetProperty("content").GetString());
        }

        [Theory]
        [InlineData(null, "stop")]
        [InlineData("stop", "stop")]
        [InlineData("length", "length")]
        [InlineData("tool_calls", "tool_calls")]
        public async Task StreamEnd_TerminalFrame_CarriesDoneReasonAndCounts(string? reason, string expectedWire)
        {
            var finishReason = reason is null ? (ChatFinishReason?)null : new ChatFinishReason(reason);
            var usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 };
            var duration = TimeSpan.FromTicks(1234560); // 123.456 ms

            var raw = await CapturePipeAsync(writer => _encoder.WriteStreamEndAsync(
                writer, "m1", usage, duration, finishReason, CancellationToken.None));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.Equal(expectedWire, root.GetProperty("done_reason").GetString());
            Assert.Equal("m1", root.GetProperty("model").GetString());
            Assert.Equal((duration.Ticks * 100), root.GetProperty("total_duration").GetInt64());
            Assert.Equal(10, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.Equal(5, root.GetProperty("eval_count").GetInt32());
        }

        [Fact]
        public async Task StreamEnd_NullUsage_OmitsCountFields()
        {
            var raw = await CapturePipeAsync(writer => _encoder.WriteStreamEndAsync(
                writer, "m", null, TimeSpan.FromSeconds(1), null, CancellationToken.None));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.Equal("stop", root.GetProperty("done_reason").GetString());
            Assert.False(root.TryGetProperty("prompt_eval_count", out _));
            Assert.False(root.TryGetProperty("eval_count", out _));
            Assert.False(root.TryGetProperty("prompt_eval_cached_count", out _));
        }

        [Theory]
        [InlineData(800)]
        [InlineData(0)] // 0 included (matches real daemons that report prompt_eval_cached_count: 0).
        public async Task StreamEnd_WithKnownCachedCount_EmitsPromptEvalCachedCount(int cached)
        {
            var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100, CachedInputTokenCount = cached };

            var raw = await CapturePipeAsync(writer => _encoder.WriteStreamEndAsync(
                writer, "m1", usage, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal(1000, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.Equal(cached, root.GetProperty("prompt_eval_cached_count").GetInt32());
        }

        [Fact]
        public async Task StreamEnd_UnknownCachedCount_OmitsPromptEvalCachedCount()
        {
            var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100 };

            var raw = await CapturePipeAsync(writer => _encoder.WriteStreamEndAsync(
                writer, "m1", usage, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal(1000, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.False(root.TryGetProperty("prompt_eval_cached_count", out _));
        }

        [Fact]
        public async Task NonStreaming_ProducesSingleObjectWithLastAssistantText()
        {
            var completion = new ChatResponse
            {
                Messages =
                [
                    new ChatMessage(ChatRole.User, "q"),
                    new ChatMessage(ChatRole.Assistant, "full answer"),
                ],
                Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 34 },
                FinishReason = ChatFinishReason.Length,
                ModelId = "ignored",
            };

            var duration = TimeSpan.FromMilliseconds(50);
            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await _encoder.WriteNonStreamingResponseAsync(stream, completion, "m1", duration, ct));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal("m1", root.GetProperty("model").GetString());
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.Equal("length", root.GetProperty("done_reason").GetString());
            Assert.Equal("full answer", root.GetProperty("message").GetProperty("content").GetString());
            Assert.Equal(duration.Ticks * 100, root.GetProperty("total_duration").GetInt64());
            Assert.Equal(12, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.Equal(34, root.GetProperty("eval_count").GetInt32());
            Assert.EndsWith("\n", raw);
        }

        [Fact]
        public async Task PipeRoundTrip_ThreeChunksPlusEnd_EveryLineIsValidNdjson()
        {
            var pipe = new Pipe();
            var drain = DrainPipeAsync(pipe);

            await _encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(ChatRole.Assistant, "a"), "m", CancellationToken.None);
            await _encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(null, "b"), "m", CancellationToken.None);
            await _encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(null, "c"), "m", CancellationToken.None);
            await _encoder.WriteStreamEndAsync(
                pipe.Writer, "m", new UsageDetails { InputTokenCount = 1, OutputTokenCount = 3 }, TimeSpan.FromSeconds(2), ChatFinishReason.Stop, CancellationToken.None);
            await pipe.Writer.CompleteAsync();

            var text = await drain;
            var lines = text.TrimEnd('\n').Split('\n');
            Assert.Equal(4, lines.Length);

            for (var i = 0; i < lines.Length; i++)
            {
                using var doc = JsonDocument.Parse(lines[i]);
                var root = doc.RootElement;
                Assert.Equal("m", root.GetProperty("model").GetString());
                Assert.Equal("assistant", root.GetProperty("message").GetProperty("role").GetString());
                Assert.True(root.TryGetProperty("created_at", out _));
            }

            Assert.Equal("a", JsonDocument.Parse(lines[0]).RootElement.GetProperty("message").GetProperty("content").GetString());
            Assert.Equal("b", JsonDocument.Parse(lines[1]).RootElement.GetProperty("message").GetProperty("content").GetString());
            Assert.Equal("c", JsonDocument.Parse(lines[2]).RootElement.GetProperty("message").GetProperty("content").GetString());

            var terminal = JsonDocument.Parse(lines[3]).RootElement;
            Assert.True(terminal.GetProperty("done").GetBoolean());
            Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        }
    }

    public class OpenAiSseResponseEncoderTests
    {
        private static readonly System.Text.RegularExpressions.Regex IdPattern =
            new(@"^chatcmpl-[0-9a-f]{24}$", System.Text.RegularExpressions.RegexOptions.Compiled);

        [Fact]
        public void ContentType_IsSse() => Assert.Equal("text/event-stream", new OpenAiSseResponseEncoder().ContentType);

        [Fact]
        public async Task StreamChunk_ProducesExactSseFrameShape()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(
                writer, new ChatResponseUpdate(ChatRole.Assistant, "hello"), "gpt-x", CancellationToken.None));

            Assert.StartsWith("data: ", raw);
            Assert.EndsWith("\n\n", raw);
            var json = raw["data: ".Length..^2];

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Matches(IdPattern, root.GetProperty("id").GetString()!);
            Assert.Equal("chat.completion.chunk", root.GetProperty("object").GetString());
            Assert.Equal(JsonValueKind.Number, root.GetProperty("created").ValueKind);
            Assert.True(root.GetProperty("created").GetInt64() > 0);
            Assert.Equal("gpt-x", root.GetProperty("model").GetString());
            var choice = root.GetProperty("choices")[0];
            Assert.Equal(0, choice.GetProperty("index").GetInt32());
            Assert.Equal("assistant", choice.GetProperty("delta").GetProperty("role").GetString());
            Assert.Equal("hello", choice.GetProperty("delta").GetProperty("content").GetString());
            Assert.Equal(JsonValueKind.Null, choice.GetProperty("finish_reason").ValueKind);
        }

        [Fact]
        public async Task StreamChunk_WithoutRoleOrText_YieldsEmptyDelta()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(
                writer, new ChatResponseUpdate(), "m", CancellationToken.None));

            var json = raw["data: ".Length..^2];
            using var doc = JsonDocument.Parse(json);
            var delta = doc.RootElement.GetProperty("choices")[0].GetProperty("delta");
            Assert.Equal(JsonValueKind.Object, delta.ValueKind);
            var properties = delta.EnumerateObject().ToList();
            Assert.Empty(properties);
        }

        [Fact]
        public async Task StreamChunk_IdIsStableAcrossAllFramesOfOneStream()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var pipe = new Pipe();
            var drain = DrainPipeAsync(pipe);
            await encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(null, "a"), "m", CancellationToken.None);
            await encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(null, "b"), "m", CancellationToken.None);
            await encoder.WriteStreamEndAsync(pipe.Writer, "m", null, TimeSpan.Zero, null, CancellationToken.None);
            await pipe.Writer.CompleteAsync();
            var text = await drain;

            var frameIds = text
                .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Where(frame => frame.StartsWith("data: ") && !frame.StartsWith("data: [DONE]"))
                .Select(frame => JsonDocument.Parse(frame["data: ".Length..]).RootElement.GetProperty("id").GetString())
                .Distinct()
                .ToList();

            var singleId = Assert.Single(frameIds);
            Assert.Matches(IdPattern, singleId);
        }

        [Fact]
        public async Task StreamEnd_WithUsage_FinishChunkThenUsageChunkThenDone()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamEndAsync(
                writer, "m", new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }, TimeSpan.FromSeconds(1),
                ChatFinishReason.Length, CancellationToken.None));

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            Assert.Equal(3, frames.Count);

            // 1. Finish chunk: empty delta + finish_reason.
            var finish = JsonDocument.Parse(frames[0]["data: ".Length..]).RootElement;
            Assert.Equal("chat.completion.chunk", finish.GetProperty("object").GetString());
            var finishChoice = finish.GetProperty("choices")[0];
            Assert.Equal(JsonValueKind.Object, finishChoice.GetProperty("delta").ValueKind);
            Assert.Equal("length", finishChoice.GetProperty("finish_reason").GetString());

            // 2. Usage chunk: empty choices + token counts.
            var usage = JsonDocument.Parse(frames[1]["data: ".Length..]).RootElement;
            Assert.Equal(0, usage.GetProperty("choices").GetArrayLength());
            Assert.Equal(10, usage.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(5, usage.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
            Assert.Equal(15, usage.GetProperty("usage").GetProperty("total_tokens").GetInt32());

            // 3. Terminator.
            Assert.Equal("data: [DONE]", frames[2]);
        }

        [Fact]
        public async Task StreamEnd_WithoutUsage_SkipsUsageChunk()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamEndAsync(
                writer, "m", null, TimeSpan.Zero, null, CancellationToken.None));

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            Assert.Equal(2, frames.Count);
            var finish = JsonDocument.Parse(frames[0]["data: ".Length..]).RootElement;
            Assert.Equal("stop", finish.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
            Assert.Equal("data: [DONE]", frames[1]);
        }

        [Fact]
        public async Task NonStreaming_ProducesChatCompletionObject()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var completion = new ChatResponse
            {
                Messages = [new ChatMessage(ChatRole.Assistant, "the full text")],
                Usage = new UsageDetails { InputTokenCount = 3, OutputTokenCount = 4 },
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "gpt-x", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Matches(IdPattern, root.GetProperty("id").GetString()!);
            Assert.Equal("chat.completion", root.GetProperty("object").GetString());
            Assert.Equal("gpt-x", root.GetProperty("model").GetString());
            var choice = root.GetProperty("choices")[0];
            Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
            Assert.Equal("the full text", choice.GetProperty("message").GetProperty("content").GetString());
            Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
            Assert.Equal(3, root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(4, root.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
            Assert.Equal(7, root.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        }

        [Fact]
        public async Task NonStreaming_NullUsage_OmitsUsageObject()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var completion = new ChatResponse
            {
                Messages = [new ChatMessage(ChatRole.Assistant, "t")],
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "m", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            Assert.False(doc.RootElement.TryGetProperty("usage", out _));
        }

        [Fact]
        public async Task StreamEnd_WithPositiveCachedCount_EmitsPromptTokensDetails()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100, CachedInputTokenCount = 800 };
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamEndAsync(
                writer, "m", usage, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None));

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            var usageFrame = JsonDocument.Parse(frames[1]["data: ".Length..]).RootElement;
            Assert.Equal(1000, usageFrame.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(800, usageFrame.GetProperty("usage").GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public async Task StreamEnd_ZeroOrUnknownCachedCount_OmitsPromptTokensDetails(int? cached)
        {
            var encoder = new OpenAiSseResponseEncoder();
            var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100, CachedInputTokenCount = cached };
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamEndAsync(
                writer, "m", usage, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None));

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            var usageFrame = JsonDocument.Parse(frames[1]["data: ".Length..]).RootElement;
            Assert.Equal(1000, usageFrame.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
            Assert.False(usageFrame.GetProperty("usage").TryGetProperty("prompt_tokens_details", out _));
        }

        [Fact]
        public async Task NonStreaming_WithCachedCount_EmitsPromptTokensDetails()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var completion = new ChatResponse
            {
                Messages = [new ChatMessage(ChatRole.Assistant, "the full text")],
                Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100, CachedInputTokenCount = 700 },
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "gpt-x", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            var usage = doc.RootElement.GetProperty("usage");
            Assert.Equal(1000, usage.GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(700, usage.GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        }

        [Fact]
        public async Task SseRoundTrip_EverySegmentStartsWithData_AndAllPayloadsParse()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var pipe = new Pipe();
            var drain = DrainPipeAsync(pipe);
            await encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(ChatRole.Assistant, "one "), "m", CancellationToken.None);
            await encoder.WriteStreamChunkAsync(pipe.Writer, new ChatResponseUpdate(null, "two"), "m", CancellationToken.None);
            await encoder.WriteStreamEndAsync(
                pipe.Writer, "m", new UsageDetails { InputTokenCount = 1, OutputTokenCount = 2 }, TimeSpan.Zero, null, CancellationToken.None);
            await pipe.Writer.CompleteAsync();
            var text = await drain;

            var segments = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            Assert.True(segments.Count >= 3);
            Assert.All(segments, segment => Assert.StartsWith("data: ", segment));
            Assert.Equal("data: [DONE]", segments[^1]);

            foreach (var segment in segments.SkipLast(1))
            {
                using var doc = JsonDocument.Parse(segment["data: ".Length..]);
                Assert.Matches(IdPattern, doc.RootElement.GetProperty("id").GetString()!);
            }
        }
    }

    // ==================================================================
    //  Task #213: tool calling / reasoning / dynamic num_ctx parsing
    // ==================================================================

    public class OpenAiParserToolReasoningTests
    {
        private readonly OpenAIChatRequestParser _parser = new();

        [Fact]
        public async Task Tools_MapToFunctionDeclarations_SkippingNonFunctionAndEmptyNames()
        {
            var (_, options, _) = await ParseAsync(_parser, """
            {
              "tools": [
                {"type": "function", "function": {
                  "name": "get_weather", "description": "weather lookup",
                  "parameters": {"type": "object", "properties": {"city": {"type": "string"}}}
                }},
                {"type": "custom", "function": {"name": "skipped-type"}},
                {"type": "function", "function": {"name": ""}},
                {"type": "function"},
                {"type": "function", "function": {"name": "no-params", "parameters": "not-an-object"}}
              ]
            }
            """);

            var tools = options.Tools;
            Assert.NotNull(tools);
            Assert.Equal(2, tools!.Count);

            var first = Assert.IsType<WireFunctionTool>(tools[0]);
            Assert.Equal("get_weather", first.Name);
            Assert.Equal("weather lookup", first.Description);
            using (var schemaDoc = JsonDocument.Parse(first.JsonSchema.GetRawText()))
            {
                Assert.Equal(JsonValueKind.Object, schemaDoc.RootElement.GetProperty("properties").ValueKind);
            }

            // Non-object parameters fall back to the MEAI default schema (an empty JSON object —
            // any input admissible; AIJsonUtilities.DefaultJsonSchema).
            var second = Assert.IsType<WireFunctionTool>(tools[1]);
            Assert.Equal("no-params", second.Name);
            Assert.Equal(JsonValueKind.Object, second.JsonSchema.ValueKind);
        }

        [Fact]
        public async Task Tools_AbsentOrNull_StayNull()
        {
            var (_, absent, _) = await ParseAsync(_parser, "{\"messages\":[]}");
            Assert.Null(absent.Tools);

            var (_, empty, _) = await ParseAsync(_parser, "{\"tools\":[]}");
            Assert.Null(empty.Tools);
        }

        [Theory]
        [InlineData("\"none\"", typeof(NoneChatToolMode))]
        [InlineData("\"auto\"", typeof(AutoChatToolMode))]
        [InlineData("\"required\"", typeof(RequiredChatToolMode))]
        [InlineData("\"AUTO\"", typeof(AutoChatToolMode))]
        [InlineData("{\"type\":\"function\",\"function\":{\"name\":\"get_weather\"}}", typeof(RequiredChatToolMode))]
        // Unknown strings (incl. legacy bare function names) and malformed objects are ignored.
        [InlineData("\"forced\"", null)]
        [InlineData("\"get_weather\"", null)]
        [InlineData("{\"bogus\":1}", null)]
        [InlineData("7", null)]
        public async Task ToolChoice_MapsToCanonicalModes(string toolChoiceJson, Type? expected)
        {
            var (_, options, _) = await ParseAsync(_parser, $"{{\"tool_choice\":{toolChoiceJson}}}");

            if (expected is null)
            {
                Assert.Null(options.ToolMode);
            }
            else
            {
                Assert.IsAssignableFrom(expected, options.ToolMode);
            }
        }

        [Fact]
        public async Task ToolChoice_NamedFunctionObject_CarriesTheRequiredFunctionName()
        {
            var (_, options, _) = await ParseAsync(_parser,
                """{"tool_choice": {"type": "function", "function": {"name": "get_weather"}}}""");

            var mode = Assert.IsType<RequiredChatToolMode>(options.ToolMode);
            Assert.Equal("get_weather", mode.RequiredFunctionName);
        }

        [Theory]
        [InlineData("\"low\"", ReasoningEffort.Low)]
        [InlineData("\"minimal\"", ReasoningEffort.Low)]
        [InlineData("\"medium\"", ReasoningEffort.Medium)]
        [InlineData("\"high\"", ReasoningEffort.High)]
        [InlineData("\"xhigh\"", ReasoningEffort.ExtraHigh)]
        [InlineData("\"extra_high\"", ReasoningEffort.ExtraHigh)]
        [InlineData("\"extra-high\"", ReasoningEffort.ExtraHigh)]
        [InlineData("\"none\"", ReasoningEffort.None)]
        [InlineData("\"HIGH\"", ReasoningEffort.High)]
        [InlineData("\"turbo\"", null)] // unknown values are ignored
        [InlineData("7", null)]          // non-string kinds never fail the parse
        public async Task ReasoningEffort_MapsToCanonicalEffort(string effortJson, ReasoningEffort? expected)
        {
            var (_, options, _) = await ParseAsync(_parser, $"{{\"reasoning_effort\":{effortJson}}}");

            if (expected is null)
            {
                Assert.Null(options.Reasoning);
            }
            else
            {
                Assert.NotNull(options.Reasoning);
                Assert.Equal(expected, options.Reasoning!.Effort);
            }
        }

        [Fact]
        public async Task OptionsNumCtx_ExtractedAsBoxedInt_OnlyPositiveInts()
        {
            var (_, positive, _) = await ParseAsync(_parser, """
            {"options": {"num_ctx": 32768, "repeat_penalty": 1.2, "keep_alive": "10m"}}
            """);
            Assert.NotNull(positive.AdditionalProperties);
            Assert.Equal(1, positive.AdditionalProperties!.Count); // ONLY num_ctx is extracted
            Assert.Equal(32768, Assert.IsType<int>(positive.AdditionalProperties["num_ctx"]));

            // Zero / negative / non-number values are dropped; an absent options object keeps a null dict.
            var (_, zero, _) = await ParseAsync(_parser, "{\"options\":{\"num_ctx\":0}}");
            Assert.True(zero.AdditionalProperties is null || !zero.AdditionalProperties.ContainsKey("num_ctx"));
            var (_, negative, _) = await ParseAsync(_parser, "{\"options\":{\"num_ctx\":-5}}");
            Assert.True(negative.AdditionalProperties is null || !negative.AdditionalProperties.ContainsKey("num_ctx"));
            var (_, stringValued, _) = await ParseAsync(_parser, "{\"options\":{\"num_ctx\":\"big\"}}");
            Assert.True(stringValued.AdditionalProperties is null || !stringValued.AdditionalProperties.ContainsKey("num_ctx"));
            var (_, absent, _) = await ParseAsync(_parser, "{\"messages\":[]}");
            Assert.Null(absent.AdditionalProperties);
        }
    }

    public class OllamaParserToolThinkTests
    {
        private readonly OllamaChatRequestParser _parser = new();

        [Fact]
        public async Task ToolsAndToolChoice_MapToCanonicalOptions()
        {
            var (_, options, _) = await ParseAsync(_parser, """
            {
              "model": "m",
              "messages": [{"role": "user", "content": "hi"}],
              "tools": [
                {"type": "function", "function": {"name": "get_weather", "description": "w", "parameters": {"type": "object"}}}
              ],
              "tool_choice": {"type": "function", "function": {"name": "get_weather"}}
            }
            """);

            var tool = Assert.IsType<WireFunctionTool>(Assert.Single(options.Tools!));
            Assert.Equal("get_weather", tool.Name);
            var mode = Assert.IsType<RequiredChatToolMode>(options.ToolMode);
            Assert.Equal("get_weather", mode.RequiredFunctionName);
        }

        [Theory]
        [InlineData("true", ReasoningEffort.High)]       // canonical "enabled" value
        [InlineData("false", ReasoningEffort.None)]
        [InlineData("\"low\"", ReasoningEffort.Low)]
        [InlineData("\"medium\"", ReasoningEffort.Medium)]
        [InlineData("\"high\"", ReasoningEffort.High)]
        [InlineData("\"HIGH\"", ReasoningEffort.High)]
        [InlineData("\"auto\"", null)]                  // unknown strings ignored
        [InlineData("7", null)]                          // numbers ignored
        [InlineData("{}", null)]                         // objects ignored
        public async Task Think_MapsToCanonicalReasoning(string thinkJson, ReasoningEffort? expected)
        {
            var (_, options, _) = await ParseAsync(_parser, $"{{\"think\":{thinkJson}}}");

            if (expected is null)
            {
                Assert.Null(options.Reasoning);
            }
            else
            {
                Assert.NotNull(options.Reasoning);
                Assert.Equal(expected, options.Reasoning!.Effort);
            }
        }

        [Fact]
        public async Task Think_Absent_LeavesReasoningNull_KeptOutOfAdditionalProperties()
        {
            // 'think' is a TOP-LEVEL field: a whitelist AdditionalProperties entry would
            // UNCONDITIONALLY overwrite OllamaSharp's canonical Reasoning→think mapping.
            var (_, options, _) = await ParseAsync(_parser, """
            {"model": "m", "prompt": "hi", "think": "low", "options": {"temperature": 0.5}}
            """);

            Assert.NotNull(options.Reasoning);
            Assert.Equal(ReasoningEffort.Low, options.Reasoning!.Effort);
            Assert.False(options.AdditionalProperties!.ContainsKey("think"));
        }
    }

    public class OpenAiSseEncoderToolReasoningTests
    {
        [Fact]
        public async Task StreamChunk_WithFunctionCallContent_RendersToolCallsDelta()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var update = new ChatResponseUpdate(ChatRole.Assistant,
            [
                new FunctionCallContent("call_9", "get_weather", new Dictionary<string, object?>
                {
                    ["city"] = "Tokyo",
                    ["days"] = 3,
                }),
            ]);

            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(writer, update, "m", CancellationToken.None));
            var delta = JsonDocument.Parse(raw["data: ".Length..^2]).RootElement.GetProperty("choices")[0].GetProperty("delta");

            // Tool-call-only update: NO spurious "content" key.
            Assert.False(delta.TryGetProperty("content", out _));
            var calls = delta.GetProperty("tool_calls");
            var call = calls[0];
            Assert.Equal(0, call.GetProperty("index").GetInt32());
            Assert.Equal("call_9", call.GetProperty("id").GetString());
            Assert.Equal("function", call.GetProperty("type").GetString());
            Assert.Equal("get_weather", call.GetProperty("function").GetProperty("name").GetString());
            // OpenAI arguments is a JSON-encoded STRING (round-trips to the argument dictionary).
            var argsString = call.GetProperty("function").GetProperty("arguments").GetString()!;
            using var argsDoc = JsonDocument.Parse(argsString);
            Assert.Equal("Tokyo", argsDoc.RootElement.GetProperty("city").GetString());
            Assert.Equal(3, argsDoc.RootElement.GetProperty("days").GetInt32());
        }

        [Fact]
        public async Task StreamChunk_WithReasoningContent_RendersReasoningContent_WithoutContentKey()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var update = new ChatResponseUpdate(ChatRole.Assistant,
            [
                new TextReasoningContent("th"),
                new TextReasoningContent("inking"),
            ]);

            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(writer, update, "m", CancellationToken.None));
            var delta = JsonDocument.Parse(raw["data: ".Length..^2]).RootElement.GetProperty("choices")[0].GetProperty("delta");

            Assert.Equal("thinking", delta.GetProperty("reasoning_content").GetString());
            Assert.False(delta.TryGetProperty("content", out _));
        }

        [Fact]
        public async Task StreamChunk_UsageOnlyUpdate_RendersNoContentKey()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var update = new ChatResponseUpdate(null, [new UsageContent(new UsageDetails { InputTokenCount = 1 })]);

            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(writer, update, "m", CancellationToken.None));
            var delta = JsonDocument.Parse(raw["data: ".Length..^2]).RootElement.GetProperty("choices")[0].GetProperty("delta");

            Assert.False(delta.TryGetProperty("content", out _));
            Assert.Equal(JsonValueKind.Object, delta.ValueKind);
        }

        [Fact]
        public async Task ToolCallIndices_AreAPerStreamRunningCounter()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(async writer =>
            {
                await encoder.WriteStreamChunkAsync(writer, new ChatResponseUpdate(null,
                    [new FunctionCallContent("c1", "a"), new FunctionCallContent("c2", "b")]), "m", CancellationToken.None);
                await encoder.WriteStreamChunkAsync(writer, new ChatResponseUpdate(null,
                    [new FunctionCallContent("c3", "c")]), "m", CancellationToken.None);
            });

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            var indices = frames.SelectMany(frame =>
                JsonDocument.Parse(frame["data: ".Length..]).RootElement
                    .GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls").EnumerateArray())
                .Select(call => call.GetProperty("index").GetInt32());
            Assert.Equal(new[] { 0, 1, 2 }, indices);
        }

        [Fact]
        public async Task StreamEnd_AfterToolCalls_UpgradesFinishReasonToToolCalls()
        {
            var encoder = new OpenAiSseResponseEncoder();
            await encoder.WriteStreamChunkAsync(PipeWriter.Create(new MemoryStream()),
                new ChatResponseUpdate(null, [new FunctionCallContent("c1", "f")]), "m", CancellationToken.None);

            // null finish → upgraded; explicit Stop → upgraded; Length → passes through.
            Assert.Equal("tool_calls", FinishOf(await CapturePipeAsync(w => encoder.WriteStreamEndAsync(w, "m", null, TimeSpan.Zero, null, CancellationToken.None))));
            Assert.Equal("tool_calls", FinishOf(await CapturePipeAsync(w => encoder.WriteStreamEndAsync(w, "m", null, TimeSpan.Zero, ChatFinishReason.Stop, CancellationToken.None))));
            Assert.Equal("length", FinishOf(await CapturePipeAsync(w => encoder.WriteStreamEndAsync(w, "m", null, TimeSpan.Zero, ChatFinishReason.Length, CancellationToken.None))));

            static string FinishOf(string raw)
            {
                var first = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)[0];
                return JsonDocument.Parse(first["data: ".Length..]).RootElement
                    .GetProperty("choices")[0].GetProperty("finish_reason").GetString()!;
            }
        }

        [Fact]
        public async Task StreamEnd_WithoutToolCalls_KeepsPlainFinishReason()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var raw = await CapturePipeAsync(w => encoder.WriteStreamEndAsync(w, "m", null, TimeSpan.Zero, null, CancellationToken.None));
            var first = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)[0];
            Assert.Equal("stop", JsonDocument.Parse(first["data: ".Length..]).RootElement
                .GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        }

        [Fact]
        public async Task NonStreaming_RendersReasoningContent_ToolCalls_AndFinishUpgrade()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var completion = new ChatResponse
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant,
                    [
                        new TextReasoningContent("pondering"),
                        new TextContent("answer"),
                        new FunctionCallContent("c1", "get_weather", new Dictionary<string, object?> { ["city"] = "Rome" }),
                    ]),
                ],
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "m", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            var choice = doc.RootElement.GetProperty("choices")[0];
            var message = choice.GetProperty("message");
            Assert.Equal("pondering", message.GetProperty("reasoning_content").GetString());
            Assert.Equal("answer", message.GetProperty("content").GetString());
            var call = message.GetProperty("tool_calls")[0];
            Assert.Equal("c1", call.GetProperty("id").GetString());
            Assert.Equal("get_weather", call.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("Rome", JsonDocument.Parse(call.GetProperty("function").GetProperty("arguments").GetString()!).RootElement.GetProperty("city").GetString());
            Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        }

        [Fact]
        public async Task NonStreaming_WithoutReasoningOrToolCalls_OmitsBothKeys()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var completion = new ChatResponse
            {
                Messages = [new ChatMessage(ChatRole.Assistant, "plain")],
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "m", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            var message = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
            Assert.False(message.TryGetProperty("reasoning_content", out _));
            Assert.False(message.TryGetProperty("tool_calls", out _));
        }

        [Fact]
        public async Task StreamChunk_LargeToolCallsTriggeringBufferResize_PreserveToolCallIndices()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var largePayload = new string('x', 1500);
            var raw = await CapturePipeAsync(async writer =>
            {
                await encoder.WriteStreamChunkAsync(writer, new ChatResponseUpdate(null,
                    [new FunctionCallContent("call_1", "write_file", new Dictionary<string, object?> { ["content"] = largePayload })]),
                    "qwen3.8:27b", CancellationToken.None);
                await encoder.WriteStreamChunkAsync(writer, new ChatResponseUpdate(null,
                    [new FunctionCallContent("call_2", "read_file", new Dictionary<string, object?> { ["path"] = "src/Program.cs" })]),
                    "qwen3.8:27b", CancellationToken.None);
            });

            var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, frames.Length);
            var firstIndex = JsonDocument.Parse(frames[0]["data: ".Length..]).RootElement
                .GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32();
            var secondIndex = JsonDocument.Parse(frames[1]["data: ".Length..]).RootElement
                .GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32();
            Assert.Equal(0, firstIndex);
            Assert.Equal(1, secondIndex);
        }

        [Fact]
        public async Task NonStreaming_LargeToolCallsTriggeringBufferResize_PreserveToolCallIndices()
        {
            var encoder = new OpenAiSseResponseEncoder();
            var largePayload = new string('y', 1500);
            var completion = new ChatResponse
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("call_1", "write_file", new Dictionary<string, object?> { ["content"] = largePayload }),
                        new FunctionCallContent("call_2", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }),
                    ]),
                ],
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "qwen3.8:27b", TimeSpan.Zero, ct));

            using var doc = JsonDocument.Parse(raw);
            var calls = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls");
            Assert.Equal(2, calls.GetArrayLength());
            Assert.Equal(0, calls[0].GetProperty("index").GetInt32());
            Assert.Equal(1, calls[1].GetProperty("index").GetInt32());
        }
    }

    public class OllamaNdjsonToolReasoningTests
    {
        [Fact]
        public async Task StreamChunk_ChatMode_RendersThinkingAndToolCalls()
        {
            var encoder = new OllamaNdjsonResponseEncoder();
            var update = new ChatResponseUpdate(ChatRole.Assistant,
            [
                new TextReasoningContent("thinking..."),
                new TextContent("sure"),
                new FunctionCallContent("c1", "get_weather", new Dictionary<string, object?>
                {
                    ["city"] = "Tokyo",
                    ["days"] = 3,
                }),
            ]);

            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(writer, update, "m1", CancellationToken.None));
            using var doc = JsonDocument.Parse(raw);
            var message = doc.RootElement.GetProperty("message");

            Assert.Equal("assistant", message.GetProperty("role").GetString());
            Assert.Equal("sure", message.GetProperty("content").GetString());
            Assert.Equal("thinking...", message.GetProperty("thinking").GetString());

            var call = message.GetProperty("tool_calls")[0];
            Assert.Equal("get_weather", call.GetProperty("function").GetProperty("name").GetString());
            // Ollama's arguments field is a JSON OBJECT (not a string).
            var arguments = call.GetProperty("function").GetProperty("arguments");
            Assert.Equal(JsonValueKind.Object, arguments.ValueKind);
            Assert.Equal("Tokyo", arguments.GetProperty("city").GetString());
            Assert.Equal(3, arguments.GetProperty("days").GetInt32());
        }

        [Fact]
        public async Task StreamChunk_WithoutReasoningOrToolCalls_OmitsBothKeys()
        {
            var encoder = new OllamaNdjsonResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamChunkAsync(
                writer, new ChatResponseUpdate(ChatRole.Assistant, "hi"), "m1", CancellationToken.None));
            using var doc = JsonDocument.Parse(raw);
            var message = doc.RootElement.GetProperty("message");
            Assert.False(message.TryGetProperty("thinking", out _));
            Assert.False(message.TryGetProperty("tool_calls", out _));
        }

        [Fact]
        public async Task StreamEnd_TerminalFrameStaysMinimal_NoThinkingOrToolCalls()
        {
            var encoder = new OllamaNdjsonResponseEncoder();
            var raw = await CapturePipeAsync(writer => encoder.WriteStreamEndAsync(
                writer, "m1", null, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None));
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.False(root.TryGetProperty("thinking", out _));
            Assert.False(root.GetProperty("message").TryGetProperty("tool_calls", out _));
            Assert.False(root.TryGetProperty("tool_calls", out _));
        }

        [Fact]
        public async Task GenerateMode_RendersResponseFramesWithoutMessageWrapper()
        {
            var encoder = new OllamaNdjsonResponseEncoder(generateShape: true);
            var pipe = new Pipe();
            var drain = DrainPipeAsync(pipe);
            await encoder.WriteStreamChunkAsync(pipe.Writer,
                new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("hmm"), new TextContent("Hel")]), "m1", CancellationToken.None);
            await encoder.WriteStreamChunkAsync(pipe.Writer,
                new ChatResponseUpdate(null, [new TextContent("lo"), new FunctionCallContent("c1", "dropped")]), "m1", CancellationToken.None);
            await encoder.WriteStreamEndAsync(pipe.Writer, "m1",
                new UsageDetails { InputTokenCount = 4, OutputTokenCount = 2 }, TimeSpan.FromSeconds(1), ChatFinishReason.Stop, CancellationToken.None);
            await pipe.Writer.CompleteAsync();

            var lines = (await drain).TrimEnd('\n').Split('\n');
            Assert.Equal(3, lines.Length);

            using var first = JsonDocument.Parse(lines[0]);
            Assert.Equal("Hel", first.RootElement.GetProperty("response").GetString());
            Assert.Equal("hmm", first.RootElement.GetProperty("thinking").GetString());
            Assert.False(first.RootElement.TryGetProperty("message", out _));
            Assert.False(first.RootElement.GetProperty("done").GetBoolean());

            // Second chunk: tool calls are DROPPED (the generate schema has no tool_calls).
            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal("lo", second.RootElement.GetProperty("response").GetString());
            Assert.False(second.RootElement.TryGetProperty("thinking", out _));
            Assert.False(second.RootElement.TryGetProperty("tool_calls", out _));

            // Terminal frame: empty response + done + counts (minimal).
            using var terminal = JsonDocument.Parse(lines[2]);
            var root = terminal.RootElement;
            Assert.Equal("", root.GetProperty("response").GetString());
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.Equal("stop", root.GetProperty("done_reason").GetString());
            Assert.Equal(4, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.Equal(2, root.GetProperty("eval_count").GetInt32());
            Assert.False(root.TryGetProperty("message", out _));
            Assert.False(root.TryGetProperty("thinking", out _));
        }

        [Fact]
        public async Task GenerateMode_NonStreaming_SingleFullFrameWithThinking()
        {
            var encoder = new OllamaNdjsonResponseEncoder(generateShape: true);
            var completion = new ChatResponse
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant,
                    [
                        new TextReasoningContent("pondering"),
                        new TextContent("the answer"),
                        new FunctionCallContent("c1", "dropped"),
                    ]),
                ],
                Usage = new UsageDetails { InputTokenCount = 9, OutputTokenCount = 3 },
                FinishReason = ChatFinishReason.Stop,
            };

            var raw = await CaptureStreamAsync(async (stream, ct) =>
                await encoder.WriteNonStreamingResponseAsync(stream, completion, "m1", TimeSpan.FromSeconds(1), ct));

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal("the answer", root.GetProperty("response").GetString());
            Assert.Equal("pondering", root.GetProperty("thinking").GetString());
            Assert.False(root.TryGetProperty("message", out _));
            Assert.False(root.TryGetProperty("tool_calls", out _));
            Assert.True(root.GetProperty("done").GetBoolean());
            Assert.Equal(9, root.GetProperty("prompt_eval_count").GetInt32());
            Assert.EndsWith("\n", raw);
        }
    }
}
