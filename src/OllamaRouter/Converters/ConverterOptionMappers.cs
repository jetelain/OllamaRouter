using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaRouter.Converters.Dtos;

namespace OllamaRouter.Converters;

/// <summary>
/// Shared canonical-mapping helpers for the inbound protocol converters (task #213): wire
/// tool definitions → <see cref="AIFunctionDeclaration"/> declarations, <c>tool_choice</c> →
/// <see cref="ChatToolMode"/>, and the reasoning switches (<c>reasoning_effort</c> /
/// <c>think</c>) → <see cref="ReasoningOptions"/>. Used by BOTH request parsers; the response
/// encoders reuse <see cref="SerializeToolArguments"/> for the OpenAI arguments string.
/// Every mapper is failure-tolerant: a value the router cannot interpret yields <c>null</c>
/// (never blocks the request).
/// </summary>
internal static class ConverterOptionMappers
{
    /// <summary>
    /// Maps parsed tool definitions onto the canonical tool list. <c>null</c> when the input is
    /// null/empty (no tools requested); entries whose <c>type</c> is not <c>"function"</c>
    /// (case-sensitive — matching both APIs) or whose <c>function.name</c> is null/empty are
    /// skipped. <see cref="WireFunctionTool"/> is the only tool shape both native target
    /// bindings map onto their wires.
    /// </summary>
    internal static IList<AITool>? MapTools(List<OpenAiToolDefinitionDto>? tools)
    {
        if (tools is null || tools.Count == 0)
        {
            return null;
        }

        List<AITool>? mapped = null;
        foreach (var tool in tools)
        {
            if (tool.Type != "function" || tool.Function is not { } function ||
                string.IsNullOrEmpty(function.Name))
            {
                continue;
            }

            mapped ??= [];
            mapped.Add(new WireFunctionTool(function.Name, function.Description, function.Parameters));
        }

        return mapped;
    }

    /// <summary>
    /// Maps the tolerant <c>tool_choice</c> element onto the canonical tool mode. Supported:
    /// the strings "none"/"auto"/"required" (OrdinalIgnoreCase) and the named-function object
    /// <c>{"type":"function","function":{"name":X}}</c> with a non-empty X. ANY other shape
    /// (unknown strings — including legacy bare function-name strings — or malformed objects)
    /// yields <c>null</c>: a tool_choice the router cannot interpret never blocks the request.
    /// </summary>
    internal static ChatToolMode? MapToolMode(JsonElement? toolChoice)
    {
        if (toolChoice is not JsonElement element)
        {
            return null;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()!.ToLowerInvariant() switch
                {
                    "none" => ChatToolMode.None,
                    "auto" => ChatToolMode.Auto,
                    "required" => ChatToolMode.RequireAny,
                    // Unknown / legacy strings: never forced onto the canonical mode.
                    _ => null,
                };
            case JsonValueKind.Object:
                if (element.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    type.GetString() == "function" &&
                    element.TryGetProperty("function", out var function) &&
                    function.ValueKind == JsonValueKind.Object &&
                    function.TryGetProperty("name", out var name) &&
                    name.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(name.GetString()))
                {
                    return ChatToolMode.RequireSpecific(name.GetString()!);
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Maps an OpenAI <c>reasoning_effort</c> element onto the canonical reasoning options:
    /// "minimal"/"low" → <see cref="ReasoningEffort.Low"/>, "medium" → Medium, "high" → High,
    /// "xhigh"/"extra_high"/"extra-high" → ExtraHigh, "none" → None (all OrdinalIgnoreCase).
    /// Any other kind or unknown value yields <c>null</c>.
    /// </summary>
    internal static ReasoningOptions? MapOpenAiReasoningEffort(JsonElement? effort)
    {
        if (effort is not JsonElement element || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        ReasoningEffort? mapped = element.GetString()?.ToLowerInvariant() switch
        {
            "minimal" or "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" or "extra_high" or "extra-high" => ReasoningEffort.ExtraHigh,
            "none" => ReasoningEffort.None,
            _ => null,
        };

        return mapped is ReasoningEffort level ? new ReasoningOptions { Effort = level } : null;
    }

    /// <summary>
    /// Maps the Ollama top-level <c>think</c> element onto the canonical reasoning options:
    /// <c>false</c> → <see cref="ReasoningEffort.None"/>; <c>true</c> →
    /// <see cref="ReasoningEffort.High"/> (the canonical "enabled" value — OllamaSharp renders it
    /// as <c>think:"high"</c> on the wire; the literal <c>true</c> has no MEAI equivalent);
    /// "low"/"medium"/"high" (OrdinalIgnoreCase) → Low/Medium/High. Numbers, objects, arrays and
    /// unknown strings yield <c>null</c>.
    /// </summary>
    internal static ReasoningOptions? MapOllamaThink(JsonElement? think)
    {
        if (think is not JsonElement element)
        {
            return null;
        }

        ReasoningEffort? mapped = element.ValueKind switch
        {
            JsonValueKind.False => ReasoningEffort.None,
            JsonValueKind.True => ReasoningEffort.High,
            JsonValueKind.String => element.GetString()?.ToLowerInvariant() switch
            {
                "low" => ReasoningEffort.Low,
                "medium" => ReasoningEffort.Medium,
                "high" => ReasoningEffort.High,
                _ => null,
            },
            _ => null,
        };

        return mapped is ReasoningEffort level ? new ReasoningOptions { Effort = level } : null;
    }

    /// <summary>
    /// Serializes a canonical tool-call argument dictionary to the JSON-object STRING shape the
    /// OpenAI wire's <c>arguments</c> field uses (<c>"{}"</c> when null). AOT-safe: the shared
    /// reflection-free JSON value walker over a plain stream. The Ollama wire uses an OBJECT
    /// instead — its encoders write the dictionary directly via <c>WriteJson</c>.
    /// </summary>
    internal static string SerializeToolArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return "{}";
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            ProtocolConverterJsonHelpers.WriteJson(writer, arguments);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
