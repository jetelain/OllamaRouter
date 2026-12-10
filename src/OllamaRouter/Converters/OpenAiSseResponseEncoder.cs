using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace OllamaRouter.Converters;

/// <summary>
/// Encodes canonical responses as OpenAI SSE (<c>/v1/chat/completions</c> wire shape:
/// <c>data: {json}</c> frames, finish chunk, optional usage chunk, <c>data: [DONE]</c>).
/// Frames are rendered with a hand-rolled <see cref="Utf8JsonWriter"/> over a pooled
/// <see cref="ArrayPool{T}"/> buffer (compact single-line JSON).
/// <para>
/// The per-stream <c>chatcmpl-</c> response id is lazily generated on the first write and reused
/// for every frame of that stream (OpenAI SDKs key the stream by <c>id</c>); the instance is
/// therefore NOT safe for concurrent streams — scope one instance per active stream.
/// </para>
/// </summary>
public sealed class OpenAiSseResponseEncoder : IChatResponseEncoder
{
    private const int FixedFrameOverhead = 200;
    private static readonly byte[] SseDone = Encoding.ASCII.GetBytes("data: [DONE]\n\n");
    private static readonly byte[] SseDataPrefix = Encoding.ASCII.GetBytes("data: ");

    private string? _responseId;
    private bool _sawToolCalls; // task #213: terminal finish_reason upgrade to "tool_calls".
    private int _toolCallIndex; // task #213: per-stream running tool-call delta index.

    public string ContentType => "text/event-stream";

    /// <summary>
    /// The lazily cached per-stream id (OpenAI SDKs key the stream by <c>id</c>); stable for the
    /// lifetime of this encoder instance.
    /// </summary>
    private string ResponseId => _responseId ??= "chatcmpl-" + Guid.NewGuid().ToString("N")[..24];

    public ValueTask WriteStreamChunkAsync(
        PipeWriter writer,
        ChatResponseUpdate update,
        string modelName,
        CancellationToken cancellationToken)
    {
        var deltaRole = update.Role.HasValue ? update.Role.Value.ToString() : null;
        // ChatResponseUpdate.Text concatenates TextContent ONLY: emit "content" when the update
        // actually carries at least one text part, so a reasoning-only / tool-call-only / usage-only
        // update renders NO spurious "content":"" (a truly empty update still renders the spec's
        // empty delta {}). Task #213: reasoning_content + tool_calls deltas join the delta object.
        var deltaContent = HasText(update) ? update.Text : null;
        var deltaReasoning = ExtractReasoning(update);
        var deltaToolCalls = ExtractToolCalls(update);
        // Capture and advance _toolCallIndex / _sawToolCalls ONCE outside the retryable
        // RentedFrameWriter render delegate: a frame larger than the initial rented buffer
        // throws and re-invokes the delegate on a larger buffer, so mutating instance state
        // inside the delegate would shift tool_calls[].index on retries.
        var baseToolCallIndex = _toolCallIndex;
        if (deltaToolCalls.Count > 0)
        {
            _sawToolCalls = true;
            _toolCallIndex += deltaToolCalls.Count;
        }

        var estimatedPayloadLength = (deltaContent?.Length ?? 0) + deltaReasoning.Length + EstimateToolCallsLength(deltaToolCalls);
        return RentedFrameWriter.WriteToPipeAsync(writer, EstimateSize(modelName, estimatedPayloadLength), (frame, json) =>
        {
            frame.AppendBytes(SseDataPrefix);
            RenderChunkHeader(json, modelName);
            json.WriteStartArray("choices");
            json.WriteStartObject();
            json.WriteNumber("index", 0);
            json.WriteStartObject("delta");
            if (deltaRole is not null)
            {
                json.WriteString("role", deltaRole);
            }

            if (deltaContent is not null)
            {
                json.WriteString("content", deltaContent);
            }

            if (deltaReasoning.Length > 0)
            {
                json.WriteString("reasoning_content", deltaReasoning);
            }

            if (deltaToolCalls.Count > 0)
            {
                RenderToolCalls(json, deltaToolCalls, baseToolCallIndex);
            }

            json.WriteEndObject();
            json.WriteNull("finish_reason");
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
            AppendSseFrameTail(frame);
        }, cancellationToken);
    }

    public ValueTask WriteStreamEndAsync(
        PipeWriter writer,
        string modelName,
        UsageDetails? usage,
        TimeSpan duration,
        ChatFinishReason? finishReason,
        CancellationToken cancellationToken)
    {
        return WriteStreamEndAsync(writer, modelName, usage, finishReason, cancellationToken);
    }

    /// <summary>
    /// Terminal sequence: finish chunk (empty delta + finish_reason), optional usage chunk
    /// (empty choices), then <c>data: [DONE]\n\n</c>.
    /// </summary>
    private async ValueTask WriteStreamEndAsync(
        PipeWriter writer,
        string modelName,
        UsageDetails? usage,
        ChatFinishReason? finishReason,
        CancellationToken cancellationToken)
    {
        var finishReasonWire = ResolveFinishReasonWire(finishReason);

        await RentedFrameWriter.WriteToPipeAsync(writer, EstimateSize(modelName), (frame, json) =>
        {
            frame.AppendBytes(SseDataPrefix);
            RenderChunkHeader(json, modelName);
            json.WriteStartArray("choices");
            json.WriteStartObject();
            json.WriteNumber("index", 0);
            json.WriteStartObject("delta");
            json.WriteEndObject();
            json.WriteString("finish_reason", finishReasonWire);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
            AppendSseFrameTail(frame);
        }, cancellationToken).ConfigureAwait(false);

        if (usage is not null)
        {
            await RentedFrameWriter.WriteToPipeAsync(writer, EstimateSize(modelName), (frame, json) =>
            {
                frame.AppendBytes(SseDataPrefix);
                RenderChunkHeader(json, modelName);
                json.WriteStartArray("choices");
                json.WriteEndArray();
                RenderUsage(json, usage);
                json.WriteEndObject();
                json.Flush();
                AppendSseFrameTail(frame);
            }, cancellationToken).ConfigureAwait(false);
        }

        await writer.WriteAsync(SseDone, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask WriteNonStreamingResponseAsync(
        Stream responseStream,
        ChatResponse completion,
        string modelName,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var content = ProtocolConverterJsonHelpers.ExtractAssistantText(completion);
        var reasoning = ProtocolConverterJsonHelpers.ExtractAssistantReasoning(completion);
        var toolCalls = ProtocolConverterJsonHelpers.ExtractAssistantToolCalls(completion);
        // Mark BEFORE resolving the finish reason (RenderToolCalls runs inside the render
        // delegate, which executes after the finish-reason string has been captured).
        if (toolCalls.Count > 0)
        {
            _sawToolCalls = true;
        }

        var finishReasonWire = ResolveFinishReasonWire(completion.FinishReason);
        UsageDetails? usage = completion.Usage;

        var estimatedPayloadLength = content.Length + reasoning.Length + EstimateToolCallsLength(toolCalls);
        return RentedFrameWriter.WriteToStreamAsync(responseStream, EstimateSize(modelName, estimatedPayloadLength), (frame, json) =>
        {
            // Single JSON object — NOT SSE — on a plain stream.
            json.WriteStartObject();
            json.WriteString("id", ResponseId);
            json.WriteString("object", "chat.completion");
            json.WriteNumber("created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            json.WriteString("model", modelName);
            json.WriteStartArray("choices");
            json.WriteStartObject();
            json.WriteNumber("index", 0);
            json.WriteStartObject("message");
            json.WriteString("role", "assistant");
            json.WriteString("content", content);
            if (reasoning.Length > 0)
            {
                json.WriteString("reasoning_content", reasoning);
            }

            if (toolCalls.Count > 0)
            {
                RenderToolCalls(json, toolCalls, 0);
            }

            json.WriteEndObject();
            json.WriteString("finish_reason", finishReasonWire);
            json.WriteEndObject();
            json.WriteEndArray();

            // usage object omitted when completion.Usage is null.
            if (usage is not null)
            {
                RenderUsage(json, usage);
            }

            json.WriteEndObject();
            json.Flush();
        }, cancellationToken);
    }

    /// <summary>
    /// Task #213: OpenAI-faithful finish_reason — upgrades a null / "stop" finish to
    /// "tool_calls" when the stream (or the non-streaming completion) rendered tool calls;
    /// explicit reasons (e.g. "length") pass through <see cref="ProtocolConverterJsonHelpers.ToWireFinishReason"/>
    /// unchanged.
    /// </summary>
    private string ResolveFinishReasonWire(ChatFinishReason? finishReason)
        => !_sawToolCalls || (finishReason is not null && finishReason != ChatFinishReason.Stop)
            ? ProtocolConverterJsonHelpers.ToWireFinishReason(finishReason)
            : "tool_calls";

    /// <summary>
    /// Task #213: renders <c>tool_calls</c> entries (streaming delta or non-streaming message —
    /// identical field order): <c>{"index":N,"id":…,"type":"function","function":{"name":…,"arguments":
    /// "&lt;JSON string&gt;"}}</c>. Each <see cref="FunctionCallContent"/> is a COMPLETE call from both
    /// native client bindings (streaming fragments are accumulated internally); <c>index</c> is a
    /// per-stream running counter and <c>id</c> is omitted when empty.
    /// </summary>
    private static void RenderToolCalls(Utf8JsonWriter json, IList<FunctionCallContent> toolCalls, int baseToolCallIndex)
    {
        var index = baseToolCallIndex;
        json.WriteStartArray("tool_calls");
        foreach (var call in toolCalls)
        {
            json.WriteStartObject();
            json.WriteNumber("index", index++);
            if (!string.IsNullOrEmpty(call.CallId))
            {
                json.WriteString("id", call.CallId);
            }

            json.WriteString("type", "function");
            json.WriteStartObject("function");
            json.WriteString("name", call.Name);
            json.WriteString("arguments", ConverterOptionMappers.SerializeToolArguments(call.Arguments));
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static int EstimateToolCallsLength(IList<FunctionCallContent> toolCalls)
    {
        var total = 0;
        foreach (var call in toolCalls)
        {
            total += 96 + call.Name.Length + (call.CallId?.Length ?? 0) + 64 * (call.Arguments?.Count ?? 0);
        }

        return total;
    }

    private static bool HasText(ChatResponseUpdate update)
    {
        foreach (var content in update.Contents)
        {
            if (content is TextContent)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Concatenation of the update's <see cref="TextReasoningContent"/> parts ("" when absent).
    /// </summary>
    private static string ExtractReasoning(ChatResponseUpdate update)
    {
        var builder = new StringBuilder();
        foreach (var content in update.Contents)
        {
            if (content is TextReasoningContent reasoning)
            {
                builder.Append(reasoning.Text);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The update's <see cref="FunctionCallContent"/> parts (empty when absent).
    /// </summary>
    private static List<FunctionCallContent> ExtractToolCalls(ChatResponseUpdate update)
        => [.. update.Contents.OfType<FunctionCallContent>()];

    /// <summary>
    /// id + object + created (unix seconds) + model — the common head of every SSE chunk frame.
    /// </summary>
    private void RenderChunkHeader(Utf8JsonWriter json, string modelName)
    {
        json.WriteStartObject();
        json.WriteString("id", ResponseId);
        json.WriteString("object", "chat.completion.chunk");
        json.WriteNumber("created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        json.WriteString("model", modelName);
    }

    /// <summary>
    /// "usage":{"prompt_tokens"?,"prompt_tokens_details":{"cached_tokens"?}?,"completion_tokens"?,"total_tokens"?} —
    /// individual fields are omitted when null; prompt_tokens_details.cached_tokens (a subset of
    /// prompt_tokens) is emitted only when known and > 0; total_tokens is the sum of the present
    /// parts (omitted when none present).
    /// </summary>
    private static void RenderUsage(Utf8JsonWriter json, UsageDetails usage)
    {
        json.WriteStartObject("usage");
        long? total = null;

        if (usage.InputTokenCount is long input)
        {
            json.WriteNumber("prompt_tokens", input);
            total = input;
        }

        if (usage.CachedInputTokenCount is long cached and > 0)
        {
            json.WriteStartObject("prompt_tokens_details");
            json.WriteNumber("cached_tokens", cached);
            json.WriteEndObject();
        }

        if (usage.OutputTokenCount is long output)
        {
            json.WriteNumber("completion_tokens", output);
            total = (total ?? 0) + output;
        }

        if (total is long sum)
        {
            json.WriteNumber("total_tokens", sum);
        }

        json.WriteEndObject();
    }

    private static void AppendSseFrameTail(RentedFrameBuffer frame)
    {
        frame.AppendByte((byte)'\n');
        frame.AppendByte((byte)'\n');
    }

    /// <summary>
    /// Initial pooled-buffer hint (fixed frame overhead + escape headroom + SSE wrapper); the
    /// growth loop in <see cref="RentedFrameWriter"/> covers any larger frame.
    /// </summary>
    private static int EstimateSize(string modelName, int contentLength = 0)
        => Math.Max(FixedFrameOverhead, FixedFrameOverhead + 8 + 4 * (modelName.Length + contentLength));
}
