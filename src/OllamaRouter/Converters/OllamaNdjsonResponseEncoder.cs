using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace OllamaRouter.Converters;

/// <summary>
/// Encodes canonical responses as Ollama NDJSON (<c>/api/chat</c> / <c>/api/generate</c> wire shape).
/// Frames are rendered with a hand-rolled <see cref="Utf8JsonWriter"/> over a pooled
/// <see cref="ArrayPool{T}"/> buffer (compact single-line JSON — the source-generated serializer
/// context is indented and therefore unsuitable for the wire). Stateless for the default chat
/// shape — safe to share across concurrent streams; a <c>generateShape</c> instance is likewise
/// stateless (the mode is a constructor value, task #213).
/// <para>
/// Task #213: chat-mode frames carry <c>message.thinking</c> (reasoning) and
/// <c>message.tool_calls</c> (Ollama's arguments field is a JSON OBJECT, not a string);
/// <c>done_reason</c> stays verbatim (real daemons report "stop" for tool calls — no upgrade).
/// Generate mode (<c>/api/generate</c> routed to an OpenAI target) emits the flat
/// <c>{"response":…,"done":…}</c> shape with <c>thinking</c> when present and DROPS tool calls
/// (the generate response schema has no tools/tool_calls). Streaming terminal done frames stay
/// minimal (no thinking/tool_calls) in both modes — mirroring real daemons.
/// </para>
/// </summary>
public sealed class OllamaNdjsonResponseEncoder : IChatResponseEncoder
{
    private const int FixedFrameOverhead = 192;

    private readonly bool _generateShape;

    /// <param name="generateShape">
    /// True for the <c>/api/generate</c> wire shape (<c>{"response":…}</c> frames, no
    /// <c>message</c> wrapper, no tool_calls); false (default) for <c>/api/chat</c>.
    /// </param>
    public OllamaNdjsonResponseEncoder(bool generateShape = false)
    {
        _generateShape = generateShape;
    }

    public string ContentType => "application/x-ndjson";

    public ValueTask WriteStreamChunkAsync(
        PipeWriter writer,
        ChatResponseUpdate update,
        string modelName,
        CancellationToken cancellationToken)
    {
        var content = update.Text ?? string.Empty;
        var thinking = ExtractReasoning(update);
        var toolCalls = update.Contents.OfType<FunctionCallContent>().ToList();
        return RentedFrameWriter.WriteToPipeAsync(writer, EstimateSize(modelName, content), (frame, json) =>
        {
            RenderFrame(json, modelName, content, done: false, null, null, null, null, null, thinking, toolCalls);
            json.Flush();
            frame.AppendByte((byte)'\n');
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
        var doneReason = ProtocolConverterJsonHelpers.ToWireFinishReason(finishReason);
        var totalDurationNs = ToNanoseconds(duration);
        long? promptEvalCount = usage?.InputTokenCount;
        long? evalCount = usage?.OutputTokenCount;
        long? promptEvalCachedCount = usage?.CachedInputTokenCount;

        // Terminal done frame stays minimal (no thinking/tool_calls) — mirrors real daemons.
        return RentedFrameWriter.WriteToPipeAsync(writer, EstimateSize(modelName, string.Empty), (frame, json) =>
        {
            RenderFrame(json, modelName, string.Empty, done: true, doneReason, totalDurationNs, promptEvalCount, evalCount, promptEvalCachedCount, null, null);
            json.Flush();
            frame.AppendByte((byte)'\n');
        }, cancellationToken);
    }

    public ValueTask WriteNonStreamingResponseAsync(
        Stream responseStream,
        ChatResponse completion,
        string modelName,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var content = ProtocolConverterJsonHelpers.ExtractAssistantText(completion);
        var thinking = ProtocolConverterJsonHelpers.ExtractAssistantReasoning(completion);
        // Tool calls render in chat mode only — the /api/generate response schema has no tool_calls.
        var toolCalls = _generateShape ? null : ProtocolConverterJsonHelpers.ExtractAssistantToolCalls(completion);
        var doneReason = ProtocolConverterJsonHelpers.ToWireFinishReason(completion.FinishReason);
        var totalDurationNs = ToNanoseconds(duration);
        long? promptEvalCount = completion.Usage?.InputTokenCount;
        long? evalCount = completion.Usage?.OutputTokenCount;
        long? promptEvalCachedCount = completion.Usage?.CachedInputTokenCount;

        return RentedFrameWriter.WriteToStreamAsync(responseStream, EstimateSize(modelName, content), (frame, json) =>
        {
            RenderFrame(json, modelName, content, done: true, doneReason, totalDurationNs, promptEvalCount, evalCount, promptEvalCachedCount, thinking, toolCalls);
            json.Flush();
            // Single NDJSON object; trailing newline written for consistency.
            frame.AppendByte((byte)'\n');
        }, cancellationToken);
    }

    /// <summary>
    /// Exact field order (chat mode): model, created_at, message, done[, done_reason,
    /// total_duration, prompt_eval_count, eval_count, prompt_eval_cached_count]; null-valued
    /// count fields are omitted. Generate mode replaces <c>message</c> with the flat
    /// <c>response</c> string (+ <c>thinking</c>). <c>thinking</c>/<c>tool_calls</c> are emitted
    /// only when non-null — the streaming terminal done frame passes null for both (stays
    /// minimal, mirroring real daemons); the non-streaming full frame carries them.
    /// </summary>
    private void RenderFrame(
        Utf8JsonWriter json,
        string modelName,
        string content,
        bool done,
        string? doneReason,
        long? totalDurationNs,
        long? promptEvalCount,
        long? evalCount,
        long? promptEvalCachedCount,
        string? thinking,
        IList<FunctionCallContent>? toolCalls)
    {
        json.WriteStartObject();
        json.WriteString("model", modelName);
        // Explicit RFC 3339 UTC rendering (the runtime's built-in DateTimeOffset format is not wire-stable).
        json.WriteString("created_at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        if (_generateShape)
        {
            json.WriteString("response", content);
            if (!string.IsNullOrEmpty(thinking))
            {
                json.WriteString("thinking", thinking);
            }
        }
        else
        {
            json.WriteStartObject("message");
            json.WriteString("role", "assistant");
            json.WriteString("content", content);
            if (!string.IsNullOrEmpty(thinking))
            {
                json.WriteString("thinking", thinking);
            }

            if (toolCalls is { Count: > 0 })
            {
                RenderToolCalls(json, toolCalls);
            }

            json.WriteEndObject();
        }

        json.WriteBoolean("done", done);

        if (done)
        {
            json.WriteString("done_reason", doneReason ?? "stop");

            // Ollama durations are int64 nanoseconds.
            json.WriteNumber("total_duration", totalDurationNs ?? 0L);

            // Count fields are emitted only when the individual count is present.
            if (promptEvalCount is long promptCount)
            {
                json.WriteNumber("prompt_eval_count", promptCount);
            }

            if (evalCount is long eval)
            {
                json.WriteNumber("eval_count", eval);
            }

            // Emitted when the cached count is KNOWN (non-null — 0 included, matching real
            // daemons that report prompt_eval_cached_count: 0).
            if (promptEvalCachedCount is long cached)
            {
                json.WriteNumber("prompt_eval_cached_count", cached);
            }
        }

        json.WriteEndObject();
    }

    /// <summary>
    /// Task #213: <c>tool_calls</c> entries in the Ollama wire shape —
    /// <c>[{"function":{"name":…,"arguments":&lt;OBJECT&gt;}}]</c>. Ollama's arguments field is a
    /// JSON OBJECT (unlike OpenAI's JSON-encoded string), written directly through the shared
    /// AOT-safe JSON value walker.
    /// </summary>
    private static void RenderToolCalls(Utf8JsonWriter json, IList<FunctionCallContent> toolCalls)
    {
        json.WriteStartArray("tool_calls");
        foreach (var call in toolCalls)
        {
            json.WriteStartObject();
            json.WriteStartObject("function");
            json.WriteString("name", call.Name);
            // WriteJson writes a COMPLETE value (property name first, then the value) — do NOT
            // wrap it in WriteStartObject (that would double-start the object).
            json.WritePropertyName("arguments");
            ProtocolConverterJsonHelpers.WriteJson(json, call.Arguments ?? new Dictionary<string, object?>());
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    /// <summary>
    /// Concatenation of the update's <see cref="TextReasoningContent"/> parts ("" when absent).
    /// </summary>
    private static string ExtractReasoning(ChatResponseUpdate update)
    {
        var builder = new System.Text.StringBuilder();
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
    /// Initial pooled-buffer hint (fixed frame overhead + escape headroom); the growth loop in
    /// <see cref="RentedFrameWriter"/> covers any larger frame.
    /// </summary>
    private static int EstimateSize(string modelName, string content)
        => Math.Max(FixedFrameOverhead, FixedFrameOverhead + 4 * (modelName.Length + content.Length));

    private static long ToNanoseconds(TimeSpan duration) => (long)(duration.Ticks * 100);
}
