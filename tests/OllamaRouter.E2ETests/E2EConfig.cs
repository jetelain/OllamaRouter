namespace OllamaRouter.E2ETests;

/// <summary>
/// Configuration for the end-to-end test run, sourced from environment variables with
/// sensible defaults matching the OllamaRouter README setup instructions.
/// </summary>
internal sealed class E2EConfig
{
    /// <summary>
    /// Base URL of the OllamaRouter instance under test.
    /// </summary>
    public string RouterUrl { get; init; } = "http://localhost:11434";

    /// <summary>
    /// Name of the model expected to be available (aliased) on both the local and remote
    /// Ollama instances behind the router.
    /// </summary>
    public string ModelName { get; init; } = "Qwen3.8-27B:latest";

    /// <summary>
    /// When true (OLLAMAROUTER_E2E_MESH=1), the live dual-router mesh scenario group runs
    /// against the real 3-node fleet (two physical routers on :11434, daemons on :11435).
    /// </summary>
    public bool MeshEnabled { get; init; }

    /// <summary>
    /// Base URL of the SECOND router in the live mesh (OLLAMAROUTER_E2E_MESH_URL_B).
    /// Router A is <see cref="RouterUrl"/>.
    /// </summary>
    public string RouterUrlB { get; init; } = "";

    /// <summary>
    /// Comma-separated target names expected in the fleet (OLLAMAROUTER_E2E_MESH_TARGETS).
    /// Used to validate the pin scenarios against the real node names.
    /// </summary>
    public string[] ExpectedTargets { get; init; } = [];

    /// <summary>
    /// Optional router API key (OLLAMAROUTER_E2E_API_KEY). When set, the cached-token pricing
    /// scenario additionally <c>PUT</c>s the cached rate (a config-affecting, key-protected
    /// endpoint) and restores it afterward; when unset the scenario only exercises the public
    /// read-only <c>GET /monitor/api</c> surface.
    /// </summary>
    public string ApiKey { get; init; } = "";

    /// <summary>
    /// When true (OLLAMAROUTER_E2E_EXTERNAL_OPENAI=1), runs the external OpenAI-compatible
    /// provider scenarios (converter dispatch, YARP pass-through, tools, reasoning, /api/show
    /// context propagation, and error handling).
    /// </summary>
    public bool ExternalOpenAiEnabled { get; init; }

    /// <summary>
    /// When true (OLLAMAROUTER_E2E_EXTERNAL_OPENAI_ONLY=1), runs ONLY the external OpenAI
    /// provider scenarios (skipping default Ollama-daemon-specific scenarios).
    /// </summary>
    public bool ExternalOpenAiOnly { get; init; }

    /// <summary>
    /// Optional fleet target name (OLLAMAROUTER_E2E_EXTERNAL_OPENAI_TARGET). When non-empty,
    /// scenarios pin requests with <c>X-OllamaRouter-Target</c> and assert the served target.
    /// </summary>
    public string ExternalOpenAiTarget { get; init; } = "";

    /// <summary>
    /// Model name used for external OpenAI provider scenarios
    /// (OLLAMAROUTER_E2E_EXTERNAL_OPENAI_MODEL; defaults to <see cref="ModelName"/>).
    /// </summary>
    public string ExternalOpenAiModel { get; init; } = "";

    /// <summary>
    /// Optional reasoning-capable model name (OLLAMAROUTER_E2E_EXTERNAL_OPENAI_REASONING_MODEL).
    /// When set, enables the reasoning/thinking E2E scenarios.
    /// </summary>
    public string ExternalOpenAiReasoningModel { get; init; } = "";

    public static E2EConfig FromEnvironment()
    {
        var expectedTargets = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_MESH_TARGETS") is { Length: > 0 } targets
            ? targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        var modelName = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_MODEL") is { Length: > 0 } model
            ? model
            : "Qwen3.8-27B:latest";
        var externalOnly = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_EXTERNAL_OPENAI_ONLY") == "1";

        return new E2EConfig
        {
            RouterUrl = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_URL") is { Length: > 0 } url
                ? url
                : "http://localhost:11434",
            ModelName = modelName,
            MeshEnabled = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_MESH") == "1",
            RouterUrlB = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_MESH_URL_B") is { Length: > 0 } urlB
                ? urlB
                : "",
            ExpectedTargets = expectedTargets,
            ApiKey = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_API_KEY") is { Length: > 0 } apiKey
                ? apiKey
                : "",
            ExternalOpenAiEnabled = externalOnly || Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_EXTERNAL_OPENAI") == "1",
            ExternalOpenAiOnly = externalOnly,
            ExternalOpenAiTarget = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_EXTERNAL_OPENAI_TARGET") is { Length: > 0 } extTarget
                ? extTarget
                : "",
            ExternalOpenAiModel = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_EXTERNAL_OPENAI_MODEL") is { Length: > 0 } extModel
                ? extModel
                : modelName,
            ExternalOpenAiReasoningModel = Environment.GetEnvironmentVariable("OLLAMAROUTER_E2E_EXTERNAL_OPENAI_REASONING_MODEL") is { Length: > 0 } extReasoning
                ? extReasoning
                : ""
        };
    }
}
