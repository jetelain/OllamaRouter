using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;

namespace OllamaRouter.Services.Recommendations;

/// <summary>
/// The native role recommendation engine (task #66, hardware-capability-aware since
/// task #168). Pure and deterministic (no I/O):
/// <list type="number">
/// <item><b>Input gate:</b> only targets with a TERMINAL benchmark status contribute
/// (<c>Succeeded</c>, <c>PartiallySucceeded</c>, <c>Failed</c>, <c>Cancelled</c>);
/// <c>Running</c> targets are excluded (their ladder is incomplete).</item>
/// <item><b>Per (catalog model × target):</b> the benchmark rows where <c>row.Model ==
/// model.Name</c> (Ordinal) and <c>row.Viable == true</c> (the runner pre-gates on the
/// frozen ≥ 20 t/s viability floor; exactly 20.0 is viable). No viable rows → the pair is
/// dropped. The largest viable row is the <i>ceiling row</i>, and the 128k role-eligibility
/// floor (task #168, <c>MinEligibleContextTokens</c> = 131 072) applies PER (model, node) to
/// <c>ceilingRow.NumCtx</c> regardless of architecture: a model can be eligible on one fleet
/// node and dropped on another, so a winner's <c>Nodes</c> list contains only its eligible
/// nodes. For MoE the ceiling row's NumCtx is exactly the <c>BaselineContext</c>, so the
/// "MoE baseline ≥ 131 072" invariant holds by construction.</item>
/// <item><b>Per-node ceiling:</b> dense → <c>ContextCeiling = max viable row NumCtx</c>
/// (evidence-driven — the ladder stops at the first non-viable row, so the largest viable
/// row IS the max safe context, and it may exceed the catalog native length),
/// <c>BaselineContext = null</c>; MoE → <c>ContextCeiling = model.NativeContext</c> (the
/// single extensible bucket, task #26), <c>BaselineContext = max viable row NumCtx</c>
/// (the optimal baseline). <c>TokensPerSecond</c> is that row's measured decode tps.</item>
/// <item><b>Role pools:</b> candidates are catalog models tagged with the role that have
/// ≥ 1 eligible node. The catalog <c>Roles</c> encode per-role eligibility (dense
/// <c>Expert</c> models ∉ <c>basic</c> / <c>junior_developer</c>; every offloadable MoE model
/// carries all five roles). For <c>basic</c> / <c>junior_developer</c>, the engine restricts
/// the pool to <see cref="CandidateModelClass.MoE"/> candidates only (never a dense Expert
/// model). For expert roles (<c>agentic_chat</c> / <c>software_architect</c> /
/// <c>senior_developer</c>), eligible <c>MoE</c> and <c>Expert</c> models compete directly by
/// <c>QualityRank</c> ascending so higher-scoring flagship MoE models (e.g.
/// <c>Qwen4-35B-A3B</c>) outrank lower-scoring dense <c>Expert</c> models (e.g.
/// <c>Qwen3.8-27B</c>).</item>
/// <item><b>Winner comparator</b> (first non-tie wins): (0) for the latency-sensitive roles
/// (<c>basic</c> / <c>junior_developer</c>) only — the task #184 RAM-resident preference:
/// a candidate with NO mmap-offloaded node profile beats an mmap candidate (candidate-level
/// projection: ANY eligible node carrying <c>UseMmap</c> counts); expert roles get no such
/// key; (1) <c>QualityRank</c> ascending —
/// the curated catalog encodes empirical accuracy/quantization tiers (<c>Qwen4-35B-A3B:q8</c>
/// 1 &gt; <c>Qwen4-35B-A3B:q4</c> 2 &gt; <c>Qwen3.8-27B:latest</c> 3 &gt;
/// <c>Qwen3.8-27B:iq3</c> 4 &gt; <c>Qwen3.6-35B-A3B:code</c> 5 &gt;
/// <c>Qwen3.6-35B-A3B:q4</c> 6 &gt; <c>Flint:q8</c> 7 &gt; <c>Flint:q4</c> 8);
/// (2) role-specific family preference (from <c>roleFamilyPreference</c>, tie-breaking equally
/// ranked candidates);
/// (3) max-node <c>ContextCeiling</c> descending; (4) max-node <c>TokensPerSecond</c>
/// descending; (5) catalog declaration order (the pool is scanned in catalog order and the
/// winner is replaced only on a strict improvement).</item>
/// <item><b>Models index:</b> one <see cref="ModelNodeProfile"/> per distinct native model
/// that won at least one role (union node rows, catalog declaration order). A role with no
/// eligible candidate anywhere is ABSENT from <see cref="FleetRecommendations.Roles"/>.</item>
/// <item><b>Context aliases (task #181):</b> every <see cref="NodeRoleProfile"/> carries the
/// alias name the Setup Wizard creates on that target, computed with the shared
/// <see cref="ModelPullNaming.TryComputeAliasName"/> rules (the same source of truth the
/// server's <c>POST /api/router/models/pull</c> endpoint uses): the per-node alias context
/// is <c>BaselineContext ?? ContextCeiling</c> — the largest viable row for dense models
/// (their ceiling) and for MoE models (their baseline; the native <c>ContextCeiling</c> is
/// deliberately NOT pinned). The <see cref="RoleRecommendation.Alias"/> is the alias of the
/// role's MOST CAPABLE winning node (max of that expression across the winner's nodes), so
/// it equals an alias actually created on at least one target. Null (JSON-omitted) when the
/// name cannot be computed.</item>
/// </list>
/// </summary>
public sealed class RecommendationEngine : IRecommendationEngine
{
    /// <inheritdoc/>
    public FleetRecommendations Generate(
        IReadOnlyList<BenchmarkTargetResult> benchmarkResults,
        IReadOnlyList<CandidateModel> catalog,
        Func<string, NodeHardwareProfile?>? hardwareProfileLookup = null,
        DateTimeOffset? generatedAt = null,
        IReadOnlyDictionary<UsageRole, IReadOnlyList<string>>? roleFamilyPreference = null)
    {
        ArgumentNullException.ThrowIfNull(benchmarkResults);
        ArgumentNullException.ThrowIfNull(catalog);
        var familyPreference = roleFamilyPreference ?? CandidateModelCatalogOptions.DefaultRoleFamilyPreference;

        // 1. Input gate: terminal-status targets only, in result (queue) order, deduplicated.
        var orderedTargets = new List<string>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetResults = new Dictionary<string, BenchmarkTargetResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in benchmarkResults)
        {
            if (result is null ||
                result.Status is BenchmarkRunStatus.Running or BenchmarkRunStatus.NotStarted)
            {
                continue;
            }

            if (seenTargets.Add(result.Target))
            {
                orderedTargets.Add(result.Target);
                targetResults[result.Target] = result;
            }
        }

        // 2. Per (model × target) node profiles: the largest viable row is the ceiling row,
        // and it must clear the 128k role-eligibility floor (task #168, per (model, node)).
        // Dictionary<string, IReadOnlyList<NodeRoleProfile>> per model, nodes in fleet order.
        var modelNodes = new Dictionary<string, List<NodeRoleProfile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in orderedTargets)
        {
            var vramMB = LookupVramMB(target, hardwareProfileLookup);
            foreach (var model in catalog)
            {
                BenchmarkContextResult? ceilingRow = null;
                foreach (var row in targetResults[target].Results)
                {
                    if (!row.Viable || !string.Equals(row.Model, model.Name, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // The ladder is ascending, so the LAST viable row is the max-NumCtx row.
                    if (ceilingRow is null || row.NumCtx > ceilingRow.NumCtx)
                    {
                        ceilingRow = row;
                    }
                }

                if (ceilingRow is null ||
                    ceilingRow.NumCtx < CandidateModelCatalogOptions.MinEligibleContextTokens)
                {
                    // No viable rows, or the viable ceiling is below the 128k role floor →
                    // the (model, node) pair is dropped (task #168).
                    continue;
                }

                var isElasticOffload = model.AllowCpuOffload;
                // Task #181: the per-node alias context = the largest viable row's NumCtx.
                // That equals profile.BaselineContext ?? profile.ContextCeiling in BOTH the
                // strict-ceiling branch (its ceiling) and the elastic-offload branch (its
                // baseline; the native ContextCeiling is deliberately NOT pinned) — hoisted
                // because a record initializer cannot reference its own target expression.
                var nodeAliasContext = ceilingRow.NumCtx;
                var profile = new NodeRoleProfile(
                    Target: target,
                    ContextCeiling: isElasticOffload ? model.NativeContext : nodeAliasContext,
                    BaselineContext: isElasticOffload ? nodeAliasContext : null,
                    TokensPerSecond: ceilingRow.DecodeTokensPerSecond,
                    VramMB: vramMB,
                    // The context-sized alias the Setup Wizard creates on this target.
                    // Task #184: the flag rides the recommendation (the alias NAME stays the
                    // plain {name}:{tag}-{ctx}k shape — one alias per model+context);
                    // useMmap is passed through for caller validation/branching only.
                    Alias: ModelPullNaming.TryComputeAliasName(model.Name, nodeAliasContext, out var nodeAlias, ceilingRow.UseMmap)
                        ? nodeAlias
                        : null,
                    // Task #184 (SSD engram offloading): the ceiling row's use_mmap latch —
                    // the runtime injection seam (middleware/preload) reads it per node.
                    UseMmap: ceilingRow.UseMmap);

                if (!modelNodes.TryGetValue(model.Name, out var nodes))
                {
                    nodes = new List<NodeRoleProfile>();
                    modelNodes[model.Name] = nodes;
                }

                nodes.Add(profile);
            }
        }

        // 3. Per role: role-filtered candidate pools + the hardware-aware comparator; the pool is
        // scanned in catalog declaration order, so the final catalog-order tie-break falls out of
        // the stable winner scan.
        var roles = new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var usageRole in new[]
        {
            UsageRole.BasicModel,
            UsageRole.AgenticChat,
            UsageRole.SoftwareArchitect,
            UsageRole.SeniorDeveloper,
            UsageRole.JuniorDeveloper
        })
        {
            // Pool: catalog declaration order. The catalog Roles encode per-role model eligibility
            // (Expert models ∉ basic/junior; every offloadable MoE model carries all five roles).
            var pool = catalog.Where(m => m.Roles.Contains(usageRole)
                                          && modelNodes.TryGetValue(m.Name, out var n) && n.Count > 0)
                              .ToList();

            if (usageRole is UsageRole.BasicModel or UsageRole.JuniorDeveloper)
            {
                // basic / junior_developer NEVER take a dense Expert model (safety net over the
                // catalog Roles).
                pool = pool.Where(m => m.ModelClass == CandidateModelClass.MoE).ToList();
            }

            CandidateModel? winner = null;
            IReadOnlyList<NodeRoleProfile> winnerNodes = [];
            foreach (var model in pool)
            {
                if (winner is null ||
                    CompareForRole(model, modelNodes[model.Name], usageRole, winner!, winnerNodes, familyPreference) < 0)
                {
                    (winner, winnerNodes) = (model, modelNodes[model.Name]);
                }
            }

            if (winner is null)
            {
                continue; // No eligible candidate anywhere → role absent from the matrix.
            }

            // Task #181: the role-level alias is the alias of the most capable winning node
            // (dense ⇒ the max ceiling, i.e. RecommendedContextWindow; MoE ⇒ the max
            // baseline) — it always exists on at least one target after the wizard run.
            var roleAliasContext = winnerNodes.Max(n => n.BaselineContext ?? n.ContextCeiling);
            var roleAlias = ModelPullNaming.TryComputeAliasName(winner.Name, roleAliasContext, out var computedRoleAlias)
                ? computedRoleAlias
                : null;
            // Task #184: the role-level flag is the flag of the node SUPPLYING the alias
            // context (first in fleet order among ties) — keeps the alias↔flag pairing
            // consistent. The per-node flags remain authoritative at runtime.
            var roleUseMmap = winnerNodes.FirstOrDefault(n => (n.BaselineContext ?? n.ContextCeiling) == roleAliasContext)?.UseMmap ?? false;
            roles[RoleAlias.ToAlias(usageRole)] = new RoleRecommendation(
                Role: RoleAlias.ToAlias(usageRole),
                Model: winner.Name,
                RecommendedContextWindow: winnerNodes.Max(n => n.ContextCeiling),
                Description: RoleDescription(usageRole),
                Nodes: winnerNodes,
                Alias: roleAlias,
                UseMmap: roleUseMmap);

            // Models index: catalog declaration order (first role win registers the model).
            if (!models.ContainsKey(winner.Name))
            {
                models[winner.Name] = new ModelNodeProfile(
                    Model: winner.Name,
                    Architecture: winner.Architecture,
                    NativeContext: winner.NativeContext,
                    Quantization: winner.Quantization,
                    Nodes: winnerNodes);
            }
        }

        return new FleetRecommendations(
            GeneratedAt: generatedAt ?? DateTimeOffset.UtcNow,
            Roles: roles,
            Models: models);
    }

    /// <summary>
    /// The role comparator, first non-tie decides: (0) for the LATENCY-SENSITIVE roles
    /// (<see cref="UsageRole.BasicModel"/> / <see cref="UsageRole.JuniorDeveloper"/>) only,
    /// a RAM-resident preference (task #184): a candidate whose eligible nodes all run the
    /// model WITHOUT mmap-offloaded weights beats an mmap candidate (the RAM-resident model
    /// serves casual traffic faster and never risks the SSD-engram latency/OOM path);
    /// candidate-level projection — a candidate counts as mmap iff ANY of its eligible
    /// <see cref="NodeRoleProfile"/>s carries <see cref="NodeRoleProfile.UseMmap"/>;
    /// (1) <c>QualityRank</c> ascending —
    /// positive ranks sort in ascending order (catalog: Qwen4-35B-A3B:q8 1 &gt;
    /// Qwen4-35B-A3B:q4 2 &gt; Qwen3.8-27B:latest 3 &gt; Qwen3.8-27B:iq3 4 &gt;
    /// Qwen3.6-35B-A3B:code 5 &gt; Qwen3.6-35B-A3B:q4 6 &gt; Flint:q8 7 &gt; Flint:q4 8), while
    /// non-positive values (<c>&lt;= 0</c>, e.g. omitted/unranked default <c>0</c>) sort
    /// after all positive ranks and tie with one another; (2) role-specific family preference,
    /// (3) max-node <c>ContextCeiling</c> descending, (4) max-node <c>TokensPerSecond</c>
    /// descending. Expert roles (<c>AgenticChat</c> / <c>SoftwareArchitect</c> /
    /// <c>SeniorDeveloper</c>) get NO UseMmap key — QualityRank decides. Catalog declaration
    /// order is the final tie-break, realized by the caller's stable winner scan (pool in
    /// catalog order, replace only on a strict improvement).
    /// <returns>Negative when the candidate beats the winner (the ascending keys compare
    /// candidate − winner; the descending keys, winner − candidate, so that "higher wins" also
    /// yields a negative result).</returns>
    /// </summary>
    private static int CompareForRole(
        CandidateModel candidate, IReadOnlyList<NodeRoleProfile> candidateNodes,
        UsageRole usageRole, CandidateModel winner, IReadOnlyList<NodeRoleProfile> winnerNodes,
        IReadOnlyDictionary<UsageRole, IReadOnlyList<string>> familyPreference)
    {
        // Task #184 (SSD engram offloading) — the FIRST key for the latency-sensitive roles:
        // a RAM-resident candidate beats an mmap winner (and vice versa). A candidate counts
        // as mmap iff ANY of its eligible node profiles carries the flag (conservative: the
        // node's flag means its only eligible configuration requires mmap). Empty/absent
        // nodes → non-mmap (fail-open). Expert roles skip this key entirely.
        if (usageRole is UsageRole.BasicModel or UsageRole.JuniorDeveloper)
        {
            var candidateMmap = candidateNodes.Any(n => n.UseMmap);
            var winnerMmap = winnerNodes.Any(n => n.UseMmap);
            if (candidateMmap != winnerMmap)
            {
                return candidateMmap ? 1 : -1; // RAM-resident candidate beats mmap winner
            }
        }

        var byQuality = EffectiveQualityRank(candidate.QualityRank)
            .CompareTo(EffectiveQualityRank(winner.QualityRank));
        if (byQuality != 0)
        {
            return byQuality;
        }

        var byFamily = FamilyPosition(usageRole, candidate.Family, familyPreference) -
                       FamilyPosition(usageRole, winner.Family, familyPreference);
        if (byFamily != 0)
        {
            return byFamily;
        }

        var byCeiling = winnerNodes.Max(n => n.ContextCeiling)
            .CompareTo(candidateNodes.Max(n => n.ContextCeiling));
        if (byCeiling != 0)
        {
            return byCeiling;
        }

        return winnerNodes.Max(n => n.TokensPerSecond)
            .CompareTo(candidateNodes.Max(n => n.TokensPerSecond));
    }

    private static int EffectiveQualityRank(int qualityRank) =>
        qualityRank > 0 ? qualityRank : int.MaxValue;

    /// <summary>
    /// The family's index in the role's ordered preference list, or the list length for
    /// unknown families (sorts after the listed families).
    /// </summary>
    private static int FamilyPosition(
        UsageRole role,
        string family,
        IReadOnlyDictionary<UsageRole, IReadOnlyList<string>> familyPreference)
    {
        if (!familyPreference.TryGetValue(role, out var list) || list.Count == 0)
        {
            return 0;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], family, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return list.Count;
    }

    /// <summary>
    /// The node's fast memory (MB) from the hardware profile; null when no profile is
    /// known (fail-open — the ceiling evidence is the benchmark ladder, not VRAM).
    /// </summary>
    private static int? LookupVramMB(string target, Func<string, NodeHardwareProfile?>? hardwareProfileLookup)
    {
        if (hardwareProfileLookup is null)
        {
            return null;
        }

        try
        {
            var profile = hardwareProfileLookup(target);
            return profile is { TotalFastMemoryMB: > 0 } ? (int)profile.TotalFastMemoryMB : null;
        }
        catch
        {
            return null; // Fail-open: a broken lookup never breaks generation.
        }
    }

    private static string RoleDescription(UsageRole role) => role switch
    {
        UsageRole.BasicModel => "General-purpose everyday assistant: fast, low-cost chat for casual Q&A and light tasks.",
        UsageRole.AgenticChat => "Agentic chat: multi-turn, tool-calling and reasoning-heavy interactive sessions.",
        UsageRole.SoftwareArchitect => "Software architect: system design, API design, trade-off analysis and codebase-wide reasoning.",
        UsageRole.SeniorDeveloper => "Senior developer: complex feature implementation, refactoring and debugging across large codebases.",
        UsageRole.JuniorDeveloper => "Junior developer: small, well-scoped coding tasks and quick question answering.",
        _ => "General-purpose assistant."
    };
}
