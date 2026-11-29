using System.Text.Json.Serialization;

namespace OllamaRouter.Endpoints.RouterApi.Models;

/// <summary>
/// <c>GET /api/router/cloud/models</c> (task #180): the full Ollama Cloud catalog
/// (<c>https://ollama.com/api/tags</c>, 30-min server-side cached, fail-soft) merged
/// case-insensitively with the fleet-discovered cloud models (catalog first, fleet extras
/// appended, catalog casing wins). <see cref="Source"/> is <c>"live"</c> (fresh ollama.com
/// fetch) | <c>"stale"</c> (previous catalog served after a failed fetch) | <c>"fleet"</c>
/// (no catalog — fleet discovery only) | <c>"none"</c> (nothing available).
/// </summary>
public sealed record RouterCloudModelsResponse(
    [property: JsonPropertyName("models")] IReadOnlyList<string> Models,
    [property: JsonPropertyName("source")] string Source);
