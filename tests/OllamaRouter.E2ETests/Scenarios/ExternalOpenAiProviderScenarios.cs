using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllamaRouter.E2ETests.Scenarios;

/// <summary>
/// Opt-in end-to-end scenarios verifying OllamaRouter against an external OpenAI-compatible
/// provider (e.g. OpenRouter, Groq, vLLM): catalog harvesting, synthesized <c>/api/show</c>
/// context propagation, Ollama↔OpenAI converter dispatch (chat, generate, tools, reasoning),
/// same-protocol YARP pass-through (<c>/v1/chat/completions</c>), and error handling.
/// </summary>
internal static class ExternalOpenAiProviderScenarios
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    public static IReadOnlyList<Scenario> All(E2EConfig config)
    {
        var scenarios = new List<Scenario>
        {
            MonitorTargetOnline(),
            CatalogDiscoveryAndShowContext(),
            OllamaChat_NonStreaming(),
            OllamaChat_Streaming(),
            OllamaGenerate_NonStreaming(),
            OllamaGenerate_Streaming(),
            OllamaChat_ToolCalling_NonStreaming(),
            OllamaChat_ToolCalling_Streaming(),
            OllamaChat_ToolResultTurn()
        };

        if (!string.IsNullOrWhiteSpace(config.ExternalOpenAiReasoningModel))
        {
            scenarios.Add(OllamaChat_Reasoning_NonStreaming());
            scenarios.Add(OllamaChat_Reasoning_Streaming());
        }

        scenarios.Add(OpenAiChatCompletions_NonStreaming());
        scenarios.Add(OpenAiChatCompletions_Streaming());
        scenarios.Add(BogusModel_ErrorHandling_NoStreak());

        return scenarios;
    }

    private static Scenario MonitorTargetOnline() =>
        new("External OpenAI: /monitor/api reports target Online with zero failure streak", async config =>
        {
            using var http = CreateClient();
            var (status, body, _) = await SendAsync(http, HttpMethod.Get, $"{TrimUrl(config)}/monitor/api", null, target: null);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200 from /monitor/api, got {(int)status}.";
            }

            if (ContainsKnownApiKeyPrefix(body))
            {
                return "API key material leaked in /monitor/api response.";
            }

            var root = JsonNode.Parse(body)?.AsObject();
            var fleet = root?["fleet"]?.AsArray();
            if (fleet is null || fleet.Count == 0)
            {
                return "Expected non-empty fleet array in /monitor/api.";
            }

            var targetNode = FindTargetNode(fleet, config.ExternalOpenAiTarget);
            if (targetNode is null)
            {
                return $"Target '{config.ExternalOpenAiTarget}' not found in /monitor/api fleet.";
            }

            var liveness = targetNode["liveness"]?.GetValue<string>();
            var streak = targetNode["failureStreak"]?.GetValue<int>() ?? -1;
            if (!string.Equals(liveness, "Online", StringComparison.OrdinalIgnoreCase))
            {
                return $"Expected target liveness Online, got '{liveness}'.";
            }

            return streak == 0 ? null : $"Expected failureStreak 0, got {streak}.";
        });

    private static Scenario CatalogDiscoveryAndShowContext() =>
        new("External OpenAI: /api/tags, /v1/models, /api/ps, and /api/show context_length propagation", async config =>
        {
            using var http = CreateClient();
            var baseUrl = TrimUrl(config);

            var (tagsStatus, tagsBody, _) = await SendAsync(http, HttpMethod.Get, $"{baseUrl}/api/tags", null, null);
            if (tagsStatus != HttpStatusCode.OK)
            {
                return $"Expected 200 from /api/tags, got {(int)tagsStatus}.";
            }

            var tags = JsonNode.Parse(tagsBody)?["models"]?.AsArray();
            if (tags is null || tags.Count == 0)
            {
                return "Expected non-empty models array from /api/tags.";
            }

            var (modelsStatus, modelsBody, _) = await SendAsync(http, HttpMethod.Get, $"{baseUrl}/v1/models", null, null);
            if (modelsStatus != HttpStatusCode.OK)
            {
                return $"Expected 200 from /v1/models, got {(int)modelsStatus}.";
            }

            var data = JsonNode.Parse(modelsBody)?["data"]?.AsArray();
            if (data is null || data.Count == 0)
            {
                return "Expected non-empty data array from /v1/models.";
            }

            var (psStatus, psBody, _) = await SendAsync(http, HttpMethod.Get, $"{baseUrl}/api/ps", null, null);
            if (psStatus != HttpStatusCode.OK || JsonNode.Parse(psBody)?["models"]?.AsArray() is null)
            {
                return $"Expected 200 with models array from /api/ps, got {(int)psStatus}.";
            }

            long? harvestedContext = null;
            foreach (var entry in data)
            {
                if (string.Equals(entry?["id"]?.GetValue<string>(), config.ExternalOpenAiModel, StringComparison.OrdinalIgnoreCase))
                {
                    harvestedContext = TryGetPositiveInt64(entry?["context_length"])
                        ?? TryGetPositiveInt64(entry?["top_provider"]?["context_length"])
                        ?? TryGetPositiveInt64(entry?["max_model_len"]);
                    break;
                }
            }

            var showReq = new JsonObject { ["model"] = config.ExternalOpenAiModel }.ToJsonString();
            var (showStatus, showBody, _) = await SendAsync(http, HttpMethod.Post, $"{baseUrl}/api/show", showReq, config.ExternalOpenAiTarget);
            if (showStatus != HttpStatusCode.OK)
            {
                return $"Expected 200 from /api/show, got {(int)showStatus}: {Preview(showBody)}";
            }

            var showJson = JsonNode.Parse(showBody);
            var detailsCtx = showJson?["details"]?["context_length"]?.GetValue<long?>();
            var infoCtx = showJson?["model_info"]?["general.context_length"]?.GetValue<long?>();
            if (detailsCtx is null or <= 0 || infoCtx is null or <= 0)
            {
                return $"Expected positive context_length in /api/show, got details={detailsCtx}, model_info={infoCtx}.";
            }

            if (harvestedContext is { } expected && (detailsCtx != expected || infoCtx != expected))
            {
                return $"Expected /api/show context_length={expected} from harvested /v1/models, got details={detailsCtx}, model_info={infoCtx}.";
            }

            return null;
        });

    private static Scenario OllamaChat_NonStreaming() =>
        new("External OpenAI: /api/chat (stream: false) converts via converter path", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = false,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with exactly one word: PONG" })
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var json = JsonNode.Parse(body);
            if (json?["done"]?.GetValue<bool>() != true)
            {
                return $"Expected done=true, got: {Preview(body)}";
            }

            if (string.IsNullOrWhiteSpace(json["message"]?["content"]?.GetValue<string>()))
            {
                return $"Expected non-empty message.content, got: {Preview(body)}";
            }

            return json["prompt_eval_count"] is null || json["eval_count"] is null
                ? $"Expected token counts on terminal frame, got: {Preview(body)}"
                : null;
        });

    private static Scenario OllamaChat_Streaming() =>
        new("External OpenAI: /api/chat (stream: true) streams NDJSON via converter path", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = true,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say hello in one short sentence." })
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            if (!headers.ContentType.Contains("application/x-ndjson", StringComparison.OrdinalIgnoreCase))
            {
                return $"Expected application/x-ndjson Content-Type, got '{headers.ContentType}'.";
            }

            var lines = SplitLines(body);
            if (lines.Count == 0)
            {
                return "Expected at least one NDJSON line.";
            }

            var content = new StringBuilder();
            JsonNode? last = null;
            var doneFalse = 0;
            foreach (var line in lines)
            {
                var node = JsonNode.Parse(line);
                if (node?["done"]?.GetValue<bool>() == false)
                {
                    doneFalse++;
                }

                content.Append(node?["message"]?["content"]?.GetValue<string>());
                last = node;
            }

            if (doneFalse == 0 || last?["done"]?.GetValue<bool>() != true)
            {
                return $"Expected streaming done=false chunks and final done=true frame (doneFalse={doneFalse}).";
            }

            if (string.IsNullOrWhiteSpace(content.ToString()))
            {
                return "Expected non-empty accumulated message.content.";
            }

            return last["prompt_eval_count"] is null || last["eval_count"] is null
                ? $"Expected token counts on final chunk, got: {Preview(lines[^1])}"
                : null;
        });

    private static Scenario OllamaGenerate_NonStreaming() =>
        new("External OpenAI: /api/generate (stream: false) emits flat response shape", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = false,
                ["prompt"] = "Reply with exactly one word: OK"
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/generate", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var json = JsonNode.Parse(body);
            if (json?["message"] is not null)
            {
                return "Expected flat /api/generate shape without a 'message' wrapper.";
            }

            if (string.IsNullOrWhiteSpace(json?["response"]?.GetValue<string>()))
            {
                return $"Expected non-empty 'response' field, got: {Preview(body)}";
            }

            return json["done"]?.GetValue<bool>() == true ? null : $"Expected done=true, got: {Preview(body)}";
        });

    private static Scenario OllamaGenerate_Streaming() =>
        new("External OpenAI: /api/generate (stream: true) streams flat NDJSON response", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = true,
                ["prompt"] = "Count from 1 to 3 separated by spaces."
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/generate", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var lines = SplitLines(body);
            var accumulated = new StringBuilder();
            JsonNode? last = null;
            foreach (var line in lines)
            {
                var node = JsonNode.Parse(line);
                if (node?["message"] is not null)
                {
                    return "Expected flat /api/generate chunk without a 'message' wrapper.";
                }

                accumulated.Append(node?["response"]?.GetValue<string>());
                last = node;
            }

            if (last?["done"]?.GetValue<bool>() != true)
            {
                return "Expected terminal done=true frame.";
            }

            return string.IsNullOrWhiteSpace(accumulated.ToString())
                ? "Expected non-empty accumulated response."
                : null;
        });

    private static Scenario OllamaChat_ToolCalling_NonStreaming() =>
        new("External OpenAI: /api/chat tool calling (stream: false) emits JSON object arguments", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = false,
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "What is the weather in Paris? Use the get_weather tool."
                }),
                ["tools"] = BuildWeatherTools()
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var json = JsonNode.Parse(body);
            var toolCalls = json?["message"]?["tool_calls"]?.AsArray();
            if (toolCalls is null || toolCalls.Count == 0)
            {
                return $"Expected tool_calls array, got: {Preview(body)}";
            }

            var fn = toolCalls[0]?["function"];
            if (!string.Equals(fn?["name"]?.GetValue<string>(), "get_weather", StringComparison.Ordinal))
            {
                return $"Expected tool call name 'get_weather', got: {Preview(body)}";
            }

            return fn?["arguments"] is JsonObject args && args["city"] is not null
                ? null
                : $"Expected function.arguments to be a JSON object with 'city', got: {Preview(body)}";
        });

    private static Scenario OllamaChat_ToolCalling_Streaming() =>
        new("External OpenAI: /api/chat tool calling (stream: true) emits JSON object arguments", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = true,
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "What is the weather in Paris? Use the get_weather tool."
                }),
                ["tools"] = BuildWeatherTools()
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var foundToolCall = false;
            JsonNode? last = null;
            foreach (var line in SplitLines(body))
            {
                var node = JsonNode.Parse(line);
                last = node;
                var toolCalls = node?["message"]?["tool_calls"]?.AsArray();
                if (toolCalls is { Count: > 0 })
                {
                    var fn = toolCalls[0]?["function"];
                    if (string.Equals(fn?["name"]?.GetValue<string>(), "get_weather", StringComparison.Ordinal) &&
                        fn?["arguments"] is JsonObject args &&
                        args["city"] is not null)
                    {
                        foundToolCall = true;
                    }
                }
            }

            if (!foundToolCall)
            {
                return $"Expected streaming tool_calls chunk for get_weather with JSON object arguments: {Preview(body)}";
            }

            return last?["done"]?.GetValue<bool>() == true ? null : "Expected final done=true frame.";
        });

    private static Scenario OllamaChat_ToolResultTurn() =>
        new("External OpenAI: /api/chat tool-result follow-up completes cleanly", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "user", ["content"] = "What is the weather in Paris? Use the get_weather tool." },
                    new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = "",
                        ["tool_calls"] = new JsonArray(new JsonObject
                        {
                            ["function"] = new JsonObject
                            {
                                ["name"] = "get_weather",
                                ["arguments"] = new JsonObject { ["city"] = "Paris" }
                            }
                        })
                    },
                    new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_name"] = "get_weather",
                        ["content"] = "{\"temp_c\": 18, \"condition\": \"sunny\"}"
                    }),
                ["tools"] = BuildWeatherTools()
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var content = JsonNode.Parse(body)?["message"]?["content"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(content)
                ? $"Expected non-empty assistant answer after tool result, got: {Preview(body)}"
                : null;
        });

    private static Scenario OllamaChat_Reasoning_NonStreaming() =>
        new("External OpenAI: /api/chat reasoning (stream: false, think: true) populates message.thinking", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiReasoningModel,
                ["stream"] = false,
                ["think"] = true,
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "How many r letters are in strawberry? Answer briefly."
                }),
                ["options"] = new JsonObject { ["num_predict"] = 512 }
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var message = JsonNode.Parse(body)?["message"];
            var thinking = message?["thinking"]?.GetValue<string>();
            var content = message?["content"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(thinking))
            {
                return $"Expected non-empty message.thinking, got: {Preview(body)}";
            }

            return string.IsNullOrWhiteSpace(content)
                ? $"Expected non-empty message.content, got: {Preview(body)}"
                : null;
        });

    private static Scenario OllamaChat_Reasoning_Streaming() =>
        new("External OpenAI: /api/chat reasoning (stream: true, think: true) streams message.thinking", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiReasoningModel,
                ["stream"] = true,
                ["think"] = true,
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "What is 17 * 23?"
                }),
                ["options"] = new JsonObject { ["num_predict"] = 512 }
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "converter");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var thinking = new StringBuilder();
            var content = new StringBuilder();
            JsonNode? last = null;
            foreach (var line in SplitLines(body))
            {
                var node = JsonNode.Parse(line);
                last = node;
                thinking.Append(node?["message"]?["thinking"]?.GetValue<string>());
                content.Append(node?["message"]?["content"]?.GetValue<string>());
            }

            if (last?["done"]?.GetValue<bool>() != true)
            {
                return "Expected terminal done=true frame.";
            }

            if (string.IsNullOrWhiteSpace(thinking.ToString()))
            {
                return "Expected non-empty accumulated message.thinking.";
            }

            return string.IsNullOrWhiteSpace(content.ToString())
                ? "Expected non-empty accumulated message.content."
                : null;
        });

    private static Scenario OpenAiChatCompletions_NonStreaming() =>
        new("External OpenAI: /v1/chat/completions (stream: false) succeeds via YARP fast path", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = false,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with exactly one word: PONG" })
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/v1/chat/completions", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "yarp");
            if (headerErr is not null)
            {
                return headerErr;
            }

            var content = JsonNode.Parse(body)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(content)
                ? $"Expected non-empty choices[0].message.content, got: {Preview(body)}"
                : null;
        });

    private static Scenario OpenAiChatCompletions_Streaming() =>
        new("External OpenAI: /v1/chat/completions (stream: true) streams SSE via YARP fast path", async config =>
        {
            using var http = CreateClient();
            var payload = new JsonObject
            {
                ["model"] = config.ExternalOpenAiModel,
                ["stream"] = true,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say hi in one short sentence." })
            }.ToJsonString();

            var (status, body, headers) = await SendAsync(http, HttpMethod.Post, $"{TrimUrl(config)}/v1/chat/completions", payload, config.ExternalOpenAiTarget);
            if (status != HttpStatusCode.OK)
            {
                return $"Expected 200, got {(int)status}: {Preview(body)}";
            }

            var headerErr = ValidateDispatchHeaders(headers, config.ExternalOpenAiTarget, "yarp");
            if (headerErr is not null)
            {
                return headerErr;
            }

            if (!headers.ContentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return $"Expected text/event-stream Content-Type, got '{headers.ContentType}'.";
            }

            if (!body.Contains("data: [DONE]", StringComparison.Ordinal))
            {
                return $"Expected SSE terminator 'data: [DONE]', got: {Preview(body)}";
            }

            var content = new StringBuilder();
            foreach (var rawLine in body.Split('\n'))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("data: ", StringComparison.Ordinal) || line == "data: [DONE]")
                {
                    continue;
                }

                var chunkJson = line["data: ".Length..];
                try
                {
                    var node = JsonNode.Parse(chunkJson);
                    content.Append(node?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>());
                }
                catch (JsonException)
                {
                    // Ignore keep-alive comments or non-JSON frames if any.
                }
            }

            return string.IsNullOrWhiteSpace(content.ToString())
                ? $"Expected non-empty streamed SSE content, got: {Preview(body)}"
                : null;
        });

    private static Scenario BogusModel_ErrorHandling_NoStreak() =>
        new("External OpenAI: bogus model surfaces clean single-line error with zero failure streak", async config =>
        {
            using var http = CreateClient();
            var baseUrl = TrimUrl(config);
            var payload = new JsonObject
            {
                ["model"] = "nonexistent-provider/does-not-exist-e2e:free",
                ["stream"] = false,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" })
            }.ToJsonString();

            var (status, body, _) = await SendAsync(http, HttpMethod.Post, $"{baseUrl}/api/chat", payload, config.ExternalOpenAiTarget);
            if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound))
            {
                return $"Expected 400 or 404 for bogus model, got {(int)status}: {Preview(body)}";
            }

            if (body.TrimEnd('\n').Contains('\n'))
            {
                return $"Expected single-line NDJSON error body, got multi-line: {Preview(body)}";
            }

            var error = JsonNode.Parse(body)?["error"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(error))
            {
                return $"Expected non-empty error field, got: {Preview(body)}";
            }

            if (error.Contains("{\"error\"", StringComparison.Ordinal))
            {
                return $"Expected extracted error message without double-encoded raw JSON, got: {Preview(error)}";
            }

            var (monitorStatus, monitorBody, _) = await SendAsync(http, HttpMethod.Get, $"{baseUrl}/monitor/api", null, null);
            if (monitorStatus != HttpStatusCode.OK)
            {
                return $"Expected 200 from /monitor/api after bogus model request, got {(int)monitorStatus}.";
            }

            var fleet = JsonNode.Parse(monitorBody)?["fleet"]?.AsArray();
            var targetNode = fleet is null ? null : FindTargetNode(fleet, config.ExternalOpenAiTarget);
            if (targetNode is null)
            {
                return "Target missing from /monitor/api after bogus model request.";
            }

            var liveness = targetNode["liveness"]?.GetValue<string>();
            var streak = targetNode["failureStreak"]?.GetValue<int>() ?? -1;
            return string.Equals(liveness, "Online", StringComparison.OrdinalIgnoreCase) && streak == 0
                ? null
                : $"Expected target Online with failureStreak=0 after upstream 4xx, got liveness='{liveness}', failureStreak={streak}.";
        });

    private static HttpClient CreateClient() => new() { Timeout = RequestTimeout };

    private static string TrimUrl(E2EConfig config) => config.RouterUrl.TrimEnd('/');

    private static JsonArray BuildWeatherTools() =>
    [
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "get_weather",
                ["description"] = "Get current weather for a city.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["city"] = new JsonObject { ["type"] = "string", ["description"] = "City name" }
                    },
                    ["required"] = new JsonArray("city")
                }
            }
        }
    ];

    private sealed record ResponseHeadersInfo(string ContentType, string Target, string DispatchMode);

    private static async Task<(HttpStatusCode Status, string Body, ResponseHeadersInfo Headers)> SendAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string? jsonBody,
        string? target)
    {
        using var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(target))
        {
            request.Headers.TryAddWithoutValidation("X-OllamaRouter-Target", target);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var contentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty;
        var servedTarget = response.Headers.TryGetValues("X-OllamaRouter-Target", out var tv)
            ? tv.FirstOrDefault() ?? string.Empty
            : string.Empty;
        var dispatchMode = response.Headers.TryGetValues("X-OllamaRouter-Dispatch-Mode", out var dv)
            ? dv.FirstOrDefault() ?? string.Empty
            : string.Empty;
        return (response.StatusCode, body, new ResponseHeadersInfo(contentType, servedTarget, dispatchMode));
    }

    private static string? ValidateDispatchHeaders(ResponseHeadersInfo headers, string expectedTarget, string expectedMode)
    {
        if (!string.IsNullOrEmpty(expectedTarget) &&
            !string.Equals(headers.Target, expectedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return $"Expected X-OllamaRouter-Target='{expectedTarget}', got '{headers.Target}'.";
        }

        if (!string.Equals(headers.DispatchMode, expectedMode, StringComparison.OrdinalIgnoreCase))
        {
            return $"Expected X-OllamaRouter-Dispatch-Mode='{expectedMode}', got '{headers.DispatchMode}'.";
        }

        return null;
    }

    private static JsonNode? FindTargetNode(JsonArray fleet, string targetName)
    {
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return fleet.FirstOrDefault(n =>
                !string.Equals(n?["name"]?.GetValue<string>(), "Cloud", StringComparison.OrdinalIgnoreCase));
        }

        return fleet.FirstOrDefault(n =>
            string.Equals(n?["name"]?.GetValue<string>(), targetName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsKnownApiKeyPrefix(string body) =>
        body.Contains("sk-or-v1-", StringComparison.Ordinal) ||
        body.Contains("gsk_", StringComparison.Ordinal) ||
        body.Contains("sk-proj-", StringComparison.Ordinal);

    private static long? TryGetPositiveInt64(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<long>(out var parsed) && parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    private static List<string> SplitLines(string body) =>
        body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Preview(string text, int max = 300) =>
        text.Length <= max ? text : text[..max] + "...";
}
