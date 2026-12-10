using System.Text.Json;
using Microsoft.Extensions.AI;

namespace OllamaRouter.Converters;

/// <summary>
/// A wire-parsed tool declaration carried into the canonical <see cref="ChatOptions.Tools"/>
/// (task #213). <see cref="AIFunctionDeclaration"/> is the ONLY tool shape the native OllamaSharp
/// 5.5.2 mapper consumes (any other <see cref="AITool"/> is silently dropped there), and the
/// native Microsoft.Extensions.AI.OpenAI binding maps it to <c>ChatTool.CreateFunctionTool</c> —
/// so both target bindings express the parsed tool definitions on their wires.
/// <para>
/// This type is NEVER STJ-serialized (both native clients read the properties directly), so no
/// serializer-context registration is needed (Native AOT safe). Instances are constructed per
/// parsed request; OllamaSharp's per-instance schema transform cache is a
/// <c>ConditionalWeakTable</c>, which keeps fresh instances allocation-cheap and leak-free.
/// </para>
/// </summary>
internal sealed class WireFunctionTool : AIFunctionDeclaration
{
    private readonly JsonElement? _parameters;

    internal WireFunctionTool(string name, string? description, JsonElement? parameters)
    {
        Name = name;
        Description = description ?? string.Empty;
        _parameters = parameters;
    }

    public override string Name { get; }

    public override string Description { get; }

    /// <summary>
    /// The declared JSON Schema when the wire <c>parameters</c> value is a JSON object; otherwise
    /// the base default (<c>{}</c> — any JSON input admissible).
    /// </summary>
    public override JsonElement JsonSchema
        => _parameters is JsonElement { ValueKind: JsonValueKind.Object } element
            ? element.Clone()
            : base.JsonSchema;
}
