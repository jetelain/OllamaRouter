using System.Text.Json;
using System.Text.Json.Nodes;
using OllamaRouter.Options;
using OllamaRouter.Services.ContextSizing;

namespace OllamaRouter.Transforms;

/// <summary>
/// Stateless request payload transformer for dynamic context sizing: injects or overwrites
/// <c>options.num_ctx</c> in the outgoing inference payload with the selected bucket from a
/// <see cref="ContextSizingDecision"/>. Pure and tolerant - an unparseable body is NEVER
/// broken (returned unchanged), no property other than <c>options.num_ctx</c> is touched, and
/// the transform is a pure function of (options, decision, request facts) so it is
/// stateless-friendly for the later Auto-Shrink Manager.
/// </summary>
public static class DynamicContextPayloadTransformer
{
    /// <summary>
    /// Applies the sizing decision to the request body:
    /// <list type="number">
    /// <item>If <c>dynamic.Enabled</c> is false (or the decision carries no positive
    /// <c>InjectedNumCtx</c>) the body is returned unchanged with a null injected value.</item>
    /// <item>The body is parsed as JSON (same tolerance as
    /// <c>OllamaRequestParser.ReplaceModelName</c>); parse failure returns the original body
    /// unchanged.</item>
    /// <item><c>options.num_ctx</c> is set (creating the <c>options</c> object when absent);
    /// every other property - including OpenAI-style <c>max_tokens</c> fields - is left
    /// untouched. Ollama's OpenAI-compatible layer reads <c>options.num_ctx</c>, which is why
    /// the <c>/v1/*</c> endpoint shapes are handled identically.</item>
    /// </list>
    /// </summary>
    /// <returns>The (possibly rewritten) JSON body and the injected <c>num_ctx</c> value
    /// (null when no rewrite happened).</returns>
    public static (string NewBody, int? InjectedNumCtx) Apply(
        string body,
        ContextSizingDecision decision,
        DynamicContextOptions dynamic)
    {
        return Apply(body, decision.InjectedNumCtx, dynamic);
    }

    /// <summary>
    /// Applies an explicit <c>num_ctx</c> value to the request body: same tolerance rules as the
    /// <see cref="Apply(string, ContextSizingDecision, DynamicContextOptions)"/> overload (unparseable
    /// body returned unchanged; only <c>options.num_ctx</c> is touched), but the value is taken
    /// directly from the caller instead of a <see cref="ContextSizingDecision"/>. This is the
    /// entry point the Auto-Shrink Manager uses to inject a lease-retained (or lease-shrunk)
    /// bucket WITHOUT re-running the stateless <see cref="DynamicContextSizingEngine.Decide"/>
    /// path. A non-positive <paramref name="injectedNumCtx"/> is treated like a disabled dynamic
    /// section (no rewrite).
    /// </summary>
    /// <returns>The (possibly rewritten) JSON body and the injected <c>num_ctx</c> value
    /// (null when no rewrite happened).</returns>
    public static (string NewBody, int? InjectedNumCtx) Apply(
        string body,
        int injectedNumCtx,
        DynamicContextOptions dynamic)
    {
        if (!dynamic.Enabled || injectedNumCtx <= 0)
        {
            return (body, null);
        }

        return ApplyExplicitNumCtx(body, injectedNumCtx);
    }

    /// <summary>
    /// Injects or overwrites <c>options.num_ctx</c> with the explicit value, regardless of
    /// <see cref="DynamicContextOptions.Enabled"/>. Used for emergency clamping (e.g. Largest-Capacity Overflow).
    /// </summary>
    public static (string NewBody, int? InjectedNumCtx) ApplyExplicitNumCtx(string body, int injectedNumCtx)
    {
        if (string.IsNullOrWhiteSpace(body) || injectedNumCtx <= 0)
        {
            return (body, null);
        }

        try
        {
            if (JsonNode.Parse(body) is not JsonObject root)
            {
                return (body, null);
            }

            if (root["options"] is JsonObject options)
            {
                options["num_ctx"] = injectedNumCtx;
            }
            else
            {
                root["options"] = new JsonObject
                {
                    ["num_ctx"] = injectedNumCtx
                };
            }

            return (root.ToJsonString(), injectedNumCtx);
        }
        catch (JsonException)
        {
            // Never break unparseable payloads: forward them untouched.
            return (body, null);
        }
    }

    /// <summary>
    /// Task #184 (SSD engram offloading): the dispatch-loop option-flag injector — applies
    /// <c>options.use_mmap = true</c> and/or an explicit <c>options.num_ctx</c> to the request
    /// body in ONE tolerant pass. Deliberately does NOT consult
    /// <see cref="DynamicContextOptions.Enabled"/> (like <see cref="ApplyExplicitNumCtx"/>):
    /// the mmap injection must work with dynamic sizing DISABLED / in PassThrough mode.
    /// <list type="bullet">
    /// <item>No-op fast path: <c>!useMmap &amp;&amp; injectedNumCtx</c> not positive → the body
    /// is returned AS-IS (no parse — byte-identical invariant for the no-op case).</item>
    /// <item>Unparseable body / non-object root → the body is returned unchanged (same
    /// tolerance as <see cref="ApplyExplicitNumCtx"/>; injection NEVER blocks a request).</item>
    /// <item><c>options</c> is created when absent; a non-object <c>options</c> value is
    /// REPLACED (mirrors <see cref="ApplyExplicitNumCtx"/> tolerance).</item>
    /// <item><c>use_mmap</c> is always set to <c>true</c> when <paramref name="useMmap"/>
    /// (idempotent even when the client already sent it); <c>num_ctx</c> only when positive.</item>
    /// </list>
    /// </summary>
    /// <returns>The (possibly rewritten) JSON body and the injected <c>num_ctx</c> value
    /// (null when no num_ctx was injected).</returns>
    public static (string NewBody, int? InjectedNumCtx) ApplyOptionFlags(string body, int? injectedNumCtx, bool useMmap)
    {
        if (!useMmap && injectedNumCtx is not > 0)
        {
            return (body, null); // no-op: no parse, byte-identical body
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return (body, null);
        }

        try
        {
            if (JsonNode.Parse(body) is not JsonObject root)
            {
                return (body, null);
            }

            if (root["options"] is not JsonObject options)
            {
                options = new JsonObject();
                root["options"] = options;
            }

            if (useMmap)
            {
                options["use_mmap"] = true;
            }

            if (injectedNumCtx is { } numCtx and > 0)
            {
                options["num_ctx"] = numCtx;
                return (root.ToJsonString(), numCtx);
            }

            return (root.ToJsonString(), null);
        }
        catch (JsonException)
        {
            // Never break unparseable payloads: forward them untouched.
            return (body, null);
        }
    }

    /// <summary>
    /// Task #214 (cloud hygiene): removes <c>options.num_ctx</c> from the request body.
    /// Cloud dispatch carries NO context semantics (ollama.com has no local KV window — the
    /// OnStarting closure already strips the Cloud context telemetry headers), so a fleet/client
    /// sized <c>num_ctx</c> must never ride to the cloud endpoint. Same tolerance contract as
    /// <see cref="ApplyExplicitNumCtx"/>: an unparseable body, a non-object root, a missing or
    /// non-object <c>options</c>, or an absent <c>num_ctx</c> returns the body UNCHANGED with
    /// <c>Removed == false</c> and never throws. Sibling <c>options</c> properties are kept
    /// (an emptied <c>options</c> object is left in place — harmless to Ollama's API layer).
    /// </summary>
    /// <returns>The (possibly rewritten) JSON body and whether a <c>num_ctx</c> was removed.</returns>
    public static (string NewBody, bool Removed) RemoveNumCtx(string body, bool removeEmptyOptions = false)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (body, false);
        }

        try
        {
            if (JsonNode.Parse(body) is not JsonObject root)
            {
                return (body, false);
            }

            if (root["options"] is JsonObject options && options.ContainsKey("num_ctx"))
            {
                options.Remove("num_ctx");
                if (removeEmptyOptions && options.Count == 0)
                {
                    root.Remove("options");
                }
                return (root.ToJsonString(), true);
            }

            return (body, false);
        }
        catch (JsonException)
        {
            // Never break unparseable payloads: forward them untouched.
            return (body, false);
        }
    }

    /// <summary>
    /// Tolerant reader of the client's static <c>options.num_ctx</c> for the four inference
    /// endpoint shapes (<c>/api/chat</c>, <c>/api/generate</c>, <c>/v1/chat/completions</c>,
    /// <c>/v1/completions</c>). Returns null when the body is unparseable, the
    /// <c>options</c>/<c>num_ctx</c> path is absent, the value is not a positive JSON number,
    /// or the root is not an object.
    /// </summary>
    public static int? ExtractClientNumCtx(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("options", out var options) &&
                options.ValueKind == JsonValueKind.Object &&
                options.TryGetProperty("num_ctx", out var numCtx) &&
                numCtx.ValueKind == JsonValueKind.Number &&
                numCtx.TryGetInt32(out var value) &&
                value > 0)
            {
                return value;
            }
        }
        catch (JsonException)
        {
            // Not JSON (or truncated): no client num_ctx.
        }

        return null;
    }
}
