using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Services.Recommendations;

/// <inheritdoc cref="IRecommendationStore"/>
public sealed partial class RecommendationStore : IRecommendationStore
{
    /// <summary>
    /// The stable empty matrix: <c>generatedAt</c> null, no roles, no models — the shape
    /// <c>GET /api/router/recommendations</c> serves when nothing is active (stable for the
    /// wizard to poll).
    /// </summary>
    public static readonly FleetRecommendations Empty = new(
        null,
        System.Collections.ObjectModel.ReadOnlyDictionary<string, RoleRecommendation>.Empty,
        System.Collections.ObjectModel.ReadOnlyDictionary<string, ModelNodeProfile>.Empty);

    private readonly ILogger<RecommendationStore>? _logger;
    private readonly object _gate = new();

    private volatile FleetRecommendations _matrix = Empty;

    /// <summary>The on-disk <c>recommended.json</c> path (used by the generate endpoint's atomic write).</summary>
    public string FilePath { get; }

    /// <summary>
    /// Creates the store over <paramref name="filePath"/> and performs the fail-soft
    /// startup load (missing file → empty matrix; corrupt file → warn + empty matrix —
    /// the router must never fail to start because of a stale file).
    /// </summary>
    public RecommendationStore(string filePath, ILogger<RecommendationStore>? logger = null)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _logger = logger;
        _matrix = LoadFromFile(failSoft: true) ?? Empty;
    }

    /// <inheritdoc/>
    public FleetRecommendations GetMatrix() => _matrix;

    /// <inheritdoc/>
    public RoleRecommendation? GetRole(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        var matrix = _matrix;
        return matrix.Roles.TryGetValue(alias, out var role) ? role : null;
    }

    /// <inheritdoc/>
    public bool TryGetNodeContextCeiling(string targetName, string modelName, out int ceiling)
    {
        ceiling = 0;
        if (string.IsNullOrWhiteSpace(targetName) || string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        var matrix = _matrix;
        var profile = FindModel(matrix, modelName);
        if (profile is null)
        {
            return false;
        }

        foreach (var node in profile.Nodes)
        {
            if (string.Equals(node.Target, targetName, StringComparison.OrdinalIgnoreCase) && node.ContextCeiling > 0)
            {
                ceiling = node.ContextCeiling;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool TryGetNodeUseMmap(string targetName, string modelName)
    {
        if (string.IsNullOrWhiteSpace(targetName) || string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        var matrix = _matrix;
        var profile = FindModel(matrix, modelName);
        if (profile is null)
        {
            return false;
        }

        foreach (var node in profile.Nodes)
        {
            if (string.Equals(node.Target, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return node.UseMmap;
            }
        }

        return false; // no matching node → fail-open (no injection)
    }

    /// <inheritdoc/>
    public bool TryGetModelProfile(string modelName, [NotNullWhen(true)] out ModelNodeProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            profile = null;
            return false;
        }

        var found = FindModel(_matrix, modelName);
        profile = found;
        return found is not null;
    }

    /// <summary>
    /// One anchored suffix shape shared with <c>ModelPullNaming.TryComputeAliasName</c>:
    /// the trailing <c>-&lt;digits&gt;[k|K]</c> context suffix of a context-alias tag.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?<tag>.+)-(?<suffix>\d+[kK]?)$")]
    private static partial System.Text.RegularExpressions.Regex ContextAliasSuffixRegex();

    /// <summary>
    /// Resolves the queried (possibly full <c>name:tag</c>) model name against the matrix's
    /// <see cref="FleetRecommendations.Models"/> index in strict priority order — ALL
    /// comparisons OrdinalIgnoreCase, names are NOT trimmed:
    /// <list type="number">
    /// <item><description>EXACT key match (the full queried name equals an index key —
    /// <c>name:tag</c> or bare <c>name</c>);</description></item>
    /// <item>ALIAS / context-alias match: the query equals a <see
    /// cref="NodeRoleProfile.Alias"/> of any profile (first profile containing a matching
    /// alias wins — aliases embed the tag, so the match is unique across profiles), OR a
    /// single context-suffix strip (the part after the LAST <c>:</c> matches
    /// <c>tag-&lt;digits&gt;[k|K]</c>; strip that ONE suffix and require an EXACT key match
    /// on the stripped <c>name:tag'</c> — no recursion);</description></item>
    /// <item><see cref="RoutingDecisionService.NormalizeModelName"/> fallback (the maintainer's
    /// Option A, 2026-12-09): a query WITHOUT an explicit tag always resolves to the
    /// first-inserted family member (today's tag-stripped behavior); a query WITH an
    /// explicit tag that missed the steps above resolves ONLY when exactly one index key
    /// shares its normalized base name — otherwise no match (fail-open) instead of
    /// silently resolving a DIFFERENT quantization of the same family (task #211).</description></item>
    /// </list>
    /// </summary>
    private static ModelNodeProfile? FindModel(FleetRecommendations matrix, string modelName)
    {
        // 1. Exact key match (the full queried name, tag included).
        foreach (var (key, modelProfile) in matrix.Models)
        {
            if (string.Equals(key, modelName, StringComparison.OrdinalIgnoreCase))
            {
                return modelProfile;
            }
        }

        // 2a. Node context-alias equality (aliases embed the quant tag, so a match is unique).
        foreach (var modelProfile in matrix.Models.Values)
        {
            foreach (var node in modelProfile.Nodes)
            {
                if (node.Alias is { } alias && string.Equals(alias, modelName, StringComparison.OrdinalIgnoreCase))
                {
                    return modelProfile;
                }
            }
        }

        // 2b. Single context-suffix strip + exact key match (mirrors the TryComputeAliasName shape).
        var lastColon = modelName.LastIndexOf(':');
        if (lastColon >= 0 && lastColon < modelName.Length - 1)
        {
            var match = ContextAliasSuffixRegex().Match(modelName[(lastColon + 1)..]);
            if (match.Success)
            {
                var stripped = string.Concat(modelName[..(lastColon + 1)], match.Groups["tag"].Value);
                foreach (var (key, modelProfile) in matrix.Models)
                {
                    if (string.Equals(key, stripped, StringComparison.OrdinalIgnoreCase))
                    {
                        return modelProfile;
                    }
                }
            }
        }

        // 3. Guarded tag-stripped fallback (Option A). Only normalization happens HERE — never
        //    before steps 1-2 (that is the task #211 collision bug).
        var queryHasTag = modelName.Contains(':');
        var queryBase = RoutingDecisionService.NormalizeModelName(modelName);
        ModelNodeProfile? fallback = null;
        var familySize = 0;
        foreach (var (key, modelProfile) in matrix.Models)
        {
            if (string.Equals(RoutingDecisionService.NormalizeModelName(key), queryBase, StringComparison.OrdinalIgnoreCase))
            {
                familySize++;
                fallback ??= modelProfile;
            }
        }

        return fallback is not null && (!queryHasTag || familySize == 1) ? fallback : null;
    }

    /// <inheritdoc/>
    public void Activate(FleetRecommendations matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        lock (_gate)
        {
            _matrix = matrix;
        }
    }

    /// <inheritdoc/>
    public bool TryActivateFromFile(out FleetRecommendations matrix)
    {
        var loaded = LoadFromFile(failSoft: true);
        if (loaded is null)
        {
            matrix = _matrix;
            return false;
        }

        Activate(loaded);
        matrix = loaded;
        return true;
    }

    /// <summary>
    /// Reads <c>recommended.json</c>; null when the file is missing/empty or unparseable
    /// (corrupt → warn-log, fail-soft). Deserializes through the source-generated
    /// <see cref="OllamaRouterJsonSerializerContext"/> (AOT-safe).
    /// </summary>
    private FleetRecommendations? LoadFromFile(bool failSoft)
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var matrix = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.FleetRecommendations);
            if (matrix is null || (matrix.Roles.Count == 0 && matrix.Models.Count == 0))
            {
                return null;
            }

            return new FleetRecommendations(
                matrix.GeneratedAt,
                new System.Collections.Generic.Dictionary<string, RoleRecommendation>(matrix.Roles, StringComparer.OrdinalIgnoreCase),
                new System.Collections.Generic.Dictionary<string, ModelNodeProfile>(matrix.Models, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (failSoft)
        {
            _logger?.LogWarning(ex,
                "Failed to read recommendation matrix from {Path}; continuing with an empty matrix.", FilePath);
            return null;
        }
    }
}
