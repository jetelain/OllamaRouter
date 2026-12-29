using OllamaRouter.E2ETests;
using OllamaRouter.E2ETests.Scenarios;

var config = E2EConfig.FromEnvironment();

Console.WriteLine("OllamaRouter end-to-end tests");
Console.WriteLine($"  Router URL: {config.RouterUrl}");
Console.WriteLine($"  Model name: {(config.ExternalOpenAiOnly ? config.ExternalOpenAiModel : config.ModelName)}");
if (config.ExternalOpenAiEnabled)
{
    Console.WriteLine($"  External OpenAI target: {(config.ExternalOpenAiTarget.Length > 0 ? config.ExternalOpenAiTarget : "(auto)")}");
    if (!config.ExternalOpenAiOnly && !string.Equals(config.ExternalOpenAiModel, config.ModelName, StringComparison.Ordinal))
    {
        Console.WriteLine($"  External OpenAI model: {config.ExternalOpenAiModel}");
    }
    if (config.ExternalOpenAiReasoningModel.Length > 0)
    {
        Console.WriteLine($"  External OpenAI reasoning model: {config.ExternalOpenAiReasoningModel}");
    }
}
Console.WriteLine();

Scenario[] scenarios;
if (config.ExternalOpenAiOnly)
{
    scenarios = ExternalOpenAiProviderScenarios.All(config).ToArray();
}
else
{
    scenarios =
    [
        OllamaNativeScenarios.ListTags(),
        OllamaNativeScenarios.ListRunningModels(),
        OllamaNativeScenarios.Chat(),
        OpenAiCompatibleScenarios.ListModels(),
        OpenAiCompatibleScenarios.ChatCompletion(),
        MonitorScenarios.GetMonitorApi(),
        MonitorScenarios.UpdateTargets(),
        MonitorScenarios.ReclaimVram(),
        MonitorScenarios.ServiceUnavailableWhenNoTargets(),
        MonitorScenarios.CachedTokenPricing(),
        MonitorScenarios.SessionUsageEndpoints(),
        SessionAffinityScenarios.ReleaseSessionAffinityLease(),
        OpenApiScenarios.GetRouterOpenApiDocument(),
        PreloadScenarios.PreloadModel()
    ];

    if (config.ExternalOpenAiEnabled)
    {
        scenarios = scenarios.Concat(ExternalOpenAiProviderScenarios.All(config)).ToArray();
    }
}

// Opt-in live dual-router mesh group (plan §5): runs only when OLLAMAROUTER_E2E_MESH=1 AND a
// second router URL (OLLAMAROUTER_E2E_MESH_URL_B) are supplied. The default single-router run
// is byte-for-byte unaffected — when the flag is off, the group is skipped with a printed notice.
if (config.MeshEnabled && config.RouterUrlB.Length > 0)
{
    scenarios = scenarios.Concat(MeshScenarios.All(config)).Concat(PreloadScenarios.Mesh(config)).ToArray();
}
else if (config.MeshEnabled)
{
    Console.WriteLine();
    Console.WriteLine("[SKIP] Live dual-router mesh scenarios skipped: set OLLAMAROUTER_E2E_MESH_URL_B to the second router's base URL.");
}

var failureCount = 0;

foreach (var scenario in scenarios)
{
    Console.Write($"- {scenario.Name} ... ");

    var result = await scenario.RunAsync(config);

    if (result.Success)
    {
        Console.WriteLine("PASS");
    }
    else
    {
        Console.WriteLine("FAIL");
        Console.WriteLine($"    {result.Message}");
        failureCount++;
    }
}

Console.WriteLine();
Console.WriteLine(failureCount == 0
    ? $"All {scenarios.Length} scenario(s) passed."
    : $"{failureCount} of {scenarios.Length} scenario(s) failed.");

return failureCount == 0 ? 0 : 1;
