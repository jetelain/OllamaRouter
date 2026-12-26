using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Recommendations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllamaRouter.Tests.Services;

/// <summary>
/// Unit tests for the native role recommendation engine (task #66, hardware-capability-aware
/// since task #168): the deterministic assignment algorithm (terminal-status gate, the 128k
/// per-(model, node) eligibility floor, largest-viable-row dense ceilings, MoE baseline +
/// native extensible limit, role-filtered pools (MoE-only for basic/junior; direct QualityRank competition for expert roles) with the QualityRank / role-family /
/// max-ceiling / max-tps / catalog-order comparator, role absence) and the live
/// <see cref="RecommendationStore"/> (fail-soft load, ceiling lookups with
/// tag-stripped/case-insensitive model matching, atomic activation, JSON round-trip).
/// Pure in-memory fixtures — no daemons, no network.
/// </summary>
public class RecommendationEngineTests
{
    private static readonly DateTimeOffset FixedStamp = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Desktop = "Desktop";
    private const string AiServer = "Aiserver";

    // ------------------------------------------------------------------
    //  Fixture builders
    // ------------------------------------------------------------------

    private static BenchmarkContextResult Row(string model, int numCtx, double tps, bool viable = true, string? reason = null, bool useMmap = false) =>
        new(model, UsageRole.AgenticChat, numCtx, 64, (long)(64e9 / tps), tps, 5_000, Viable: viable, Reason: reason, UseMmap: useMmap);

    /// <summary>
    /// A sizing-pruned row in the exact shape the runner records for a model that cannot fit
    /// on the node (all-zero measurements, non-viable, "sizing-pruned" reason, task #166).
    /// The engine only reads Viable == true rows, so this is behaviorally identical to zero
    /// rows (task #168 decision 6) — used where it documents intent.
    /// </summary>
    private static BenchmarkContextResult PrunedRow(string model, int numCtx = 32_768) =>
        new(model, UsageRole.AgenticChat, numCtx, 0, 0, 0, 0, Viable: false, Reason: "sizing-pruned");

    /// <summary>
    /// A synthetic all-5-role MoE model (the catalog's universal-fallback shape) for the
    /// single-model boundary catalogs (task #168 floor-boundary facts).
    /// </summary>
    private static CandidateModel AllRoleMoe(string name) => new(
        name,
        [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
         UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
        "MoE", 35_000_000_000, 3_200_000_000, "q4", 4, 41, 2, 128, 262_144, 131_072,
        ModelClass: CandidateModelClass.MoE,
        AllowCpuOffload: true);

    /// <summary>
    /// A synthetic all-5-role MoE model with an EXPLICIT QualityRank (the task #184 mixed
    /// fixture needs a deterministic QualityRank key: q8 = 1 beats q4 = 2), same family for
    /// both quantizations (the family key ties) and offloadable (the MoE elastic shape).
    /// </summary>
    private static CandidateModel RankedMoe(string name, int qualityRank, string quantization) => new(
        name,
        [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
         UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
        "MoE", 35_000_000_000, 3_200_000_000, quantization, 4, 41, 2, 128, 262_144, 131_072,
        ModelClass: CandidateModelClass.MoE,
        AllowCpuOffload: true,
        Family: "Engram",
        QualityRank: qualityRank);

    private static NodeHardwareProfile Profile(string name, long totalFastMemoryMB) => new(
        name, "linux", "x64", false, 32_768, SystemRamType.Ddr5,
        [new GpuDeviceProfile("Nvidia", "GeForce", (int)totalFastMemoryMB, "GDDR6", 256, 448)],
        totalFastMemoryMB, 448.0);

    private static readonly IReadOnlyList<CandidateModel> Catalog = CandidateModelCatalogOptions.DefaultModels;

    /// <summary>
    /// The spec example fleet (task #166 names): jetelain/Qwen3.8-27B:latest viable to
    /// 49 152 on Desktop and 262 144 on Aiserver (evidence at the 262 144 catalog native);
    /// jetelain/Qwen3.6-35B-A3B:q4 viable to 131 072 everywhere; jetelain/Flint:q4 (MoE)
    /// viable to 65 536 on Desktop (next row non-viable) / 131 072 on Aiserver.
    /// </summary>
    private static IReadOnlyList<BenchmarkTargetResult> DefaultFleetResults() =>
    [
        new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded,
            FixedStamp.AddMinutes(-20), FixedStamp.AddMinutes(-10),
        [
            Row("jetelain/Qwen3.6-35B-A3B:q4", 16_384, 90.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 32_768, 84.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 49_152, 77.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 65_536, 70.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 48.0),
            Row("jetelain/Qwen3.8-27B:latest", 16_384, 45.0),
            Row("jetelain/Qwen3.8-27B:latest", 32_768, 40.0),
            Row("jetelain/Qwen3.8-27B:latest", 49_152, 33.0),
            Row("jetelain/Qwen3.8-27B:latest", 65_536, 12.0, viable: false, reason: "below-threshold"),
            Row("jetelain/Flint:q4", 16_384, 55.0),
            Row("jetelain/Flint:q4", 32_768, 51.0),
            Row("jetelain/Flint:q4", 65_536, 42.0),
            Row("jetelain/Flint:q4", 131_072, 14.0, viable: false, reason: "below-threshold")
        ]),
        new BenchmarkTargetResult(AiServer, BenchmarkRunStatus.Succeeded,
            FixedStamp.AddMinutes(-10), FixedStamp,
        [
            Row("jetelain/Qwen3.6-35B-A3B:q4", 16_384, 95.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 32_768, 91.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 49_152, 88.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 65_536, 82.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 61.0),
            Row("jetelain/Qwen3.8-27B:latest", 16_384, 30.0),
            Row("jetelain/Qwen3.8-27B:latest", 32_768, 29.0),
            Row("jetelain/Qwen3.8-27B:latest", 49_152, 28.0),
            Row("jetelain/Qwen3.8-27B:latest", 65_536, 27.0),
            Row("jetelain/Qwen3.8-27B:latest", 131_072, 25.5),
            Row("jetelain/Qwen3.8-27B:latest", 184_320, 24.0),
            Row("jetelain/Qwen3.8-27B:latest", 262_144, 22.5),
            Row("jetelain/Flint:q4", 16_384, 60.0),
            Row("jetelain/Flint:q4", 32_768, 57.0),
            Row("jetelain/Flint:q4", 65_536, 49.0),
            Row("jetelain/Flint:q4", 131_072, 38.0),
            Row("jetelain/Flint:q4", 131_072, 38.0)
        ])
    ];

    // ------------------------------------------------------------------
    //  Engine: per-node ceilings
    // ------------------------------------------------------------------

    [Fact]
    public void Generate_DensePerNodeCeilings_LargestViableRowWins_EvidenceMayExceedNative()
    {
        var engine = new RecommendationEngine();
        // Catalog restricted to the curated dense flagship so its per-node shape is exercised
        // through the roles it carries alone (it would win the expert roles anyway in this fixture
        // — rank 3 — with the full catalog).
        var denseCatalog = new[]
        {
            CandidateModelCatalogOptions.DefaultModels.First(m => m.Name == "jetelain/Qwen3.8-27B:latest")
        };
        var matrix = engine.Generate(
            DefaultFleetResults(), denseCatalog,
            hardwareProfileLookup: name => name switch
            {
                Desktop => Profile(Desktop, 16_384),
                AiServer => Profile(AiServer, 98_304),
                _ => null
            },
            generatedAt: FixedStamp);

        var qwen = matrix.Models["jetelain/Qwen3.8-27B:latest"];
        Assert.Equal("Dense", qwen.Architecture);
        Assert.Equal(262_144, qwen.NativeContext);

        // Desktop's 49 152 viable ceiling is BELOW the 128k role-eligibility floor (task #168)
        // → the (model, Desktop) pair is dropped; only the eligible Aiserver node remains in
        // the winner's Nodes list.
        Assert.Equal([AiServer], qwen.Nodes.Select(n => n.Target).ToList());

        var server = qwen.Nodes[0];
        Assert.Equal(262_144, server.ContextCeiling);        // evidence at the 262 144 native
        Assert.Null(server.BaselineContext);                 // dense: no baseline bucket
        Assert.Equal(22.5, server.TokensPerSecond);          // tps of the 262 144 row
        Assert.Equal(98_304, server.VramMB);
        // Task #181: the dense per-node alias = the ceiling-row context (262 144 → 256k).
        Assert.Equal("jetelain/Qwen3.8-27B:latest-256k", server.Alias);
    }

    [Fact]
    public void Generate_MoeShape_NativeContextCeiling_WithLargestViableBaseline()
    {
        var engine = new RecommendationEngine();
        // Catalog restricted to the curated MoE model so the MoE node shape is exercised
        // through the roles it carries alone.
        var moeCatalog = new[]
        {
            CandidateModelCatalogOptions.DefaultModels.First(m => m.Name == "jetelain/Flint:q4")
        };
        var matrix = engine.Generate(DefaultFleetResults(), moeCatalog, generatedAt: FixedStamp);

        var moe = matrix.Models["jetelain/Flint:q4"];
        Assert.Equal("MoE", moe.Architecture);

        // Desktop's 65 536 viable ceiling is below the 128k floor (task #168) → pair dropped;
        // only Aiserver (largest viable row 131 072) survives.
        Assert.Equal([AiServer], moe.Nodes.Select(n => n.Target).ToList());
        var node = moe.Nodes[0];
        Assert.Equal(262_144, node.ContextCeiling);      // the model's native context (single extensible bucket)
        Assert.Equal(131_072, node.BaselineContext);     // largest viable row, ≥ floor by construction
        Assert.Equal(38.0, node.TokensPerSecond);
        // Task #181: the MoE per-node alias = the BASELINE context (131 072 → 128k), NOT the
        // 262 144 native ceiling (the native length is deliberately not pinned).
        Assert.Equal("jetelain/Flint:q4-128k", node.Alias);
    }

    [Fact]
    public void Generate_DenseMultiNodeWinner_PerNodeAliasesDiffer_RoleAliasIsMostCapableNode()
    {
        // Task #181: a dense model eligible on BOTH nodes with DIFFERENT ceilings (Desktop
        // 131 072, Aiserver 262 144) → the per-node aliases differ (-128k / -256k) while the
        // ROLE alias is the most-capable node's alias (-256k), so it always exists on at
        // least one target after the wizard run.
        var denseCatalog = new[]
        {
            CandidateModelCatalogOptions.DefaultModels.First(m => m.Name == "jetelain/Qwen3.8-27B:latest")
        };
        var results = new List<BenchmarkTargetResult>
        {
            new(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.8-27B:latest", 131_072, 40.0)
            ]),
            new(AiServer, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.8-27B:latest", 262_144, 22.5)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, denseCatalog, generatedAt: FixedStamp);

        var role = matrix.Roles["senior_developer"];
        Assert.Equal("jetelain/Qwen3.8-27B:latest", role.Model);
        Assert.Equal(262_144, role.RecommendedContextWindow);
        Assert.Equal("jetelain/Qwen3.8-27B:latest-256k", role.Alias);   // max-ceiling node alias
        var byTarget = role.Nodes.ToDictionary(n => n.Target, StringComparer.Ordinal);
        Assert.Equal("jetelain/Qwen3.8-27B:latest-128k", byTarget[Desktop].Alias);
        Assert.Equal("jetelain/Qwen3.8-27B:latest-256k", byTarget[AiServer].Alias);
    }

    [Fact]
    public void Generate_DefaultFixture_Post168_HardwareAwareWinners()
    {
        // Hardware-aware winners for the default fixture: the 128k floor drops the Desktop
        // nodes (Qwen3.8-27B:latest ceiling 49 152, Flint:q4 ceiling 65 536), leaving eligible
        // pairs: Qwen3.6-35B-A3B:q4 on BOTH nodes, Qwen3.8-27B:latest + Flint:q4 on Aiserver
        // only. basic + junior_developer → Qwen3.6:q4 (rank 6 beats Flint:q4 rank 8 on BOTH
        // nodes); all three expert roles → Qwen3.8-27B:latest (rank 3 on Aiserver).
        var engine = new RecommendationEngine();
        var matrix = engine.Generate(DefaultFleetResults(), Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        foreach (var alias in new[] { "basic", "junior_developer" })
        {
            Assert.Equal("jetelain/Qwen3.6-35B-A3B:q4", matrix.Roles[alias].Model);
            Assert.Equal(262_144, matrix.Roles[alias].RecommendedContextWindow);
            Assert.Equal([Desktop, AiServer], matrix.Roles[alias].Nodes.Select(n => n.Target).ToList());
            // Task #181: role-level aliases — MoE winner = the max baseline alias
            // (131 072 → 128k on both nodes, identical per-node aliases).
            Assert.Equal("jetelain/Qwen3.6-35B-A3B:q4-128k", matrix.Roles[alias].Alias);
            Assert.All(matrix.Roles[alias].Nodes, n => Assert.Equal("jetelain/Qwen3.6-35B-A3B:q4-128k", n.Alias));
        }

        foreach (var alias in new[] { "agentic_chat", "software_architect", "senior_developer" })
        {
            Assert.Equal("jetelain/Qwen3.8-27B:latest", matrix.Roles[alias].Model);
            Assert.Equal(262_144, matrix.Roles[alias].RecommendedContextWindow);
            Assert.Equal([AiServer], matrix.Roles[alias].Nodes.Select(n => n.Target).ToList());
            // The dense expert winner's role alias = its (single) ceiling-row context.
            Assert.Equal("jetelain/Qwen3.8-27B:latest-256k", matrix.Roles[alias].Alias);
        }

        // The Models index covers exactly the two winners.
        Assert.Equal(2, matrix.Models.Count);
        Assert.All(matrix.Roles.Values, r => Assert.False(string.IsNullOrWhiteSpace(r.Description)));
    }

    [Fact]
    public void Generate_VramMBNull_WhenNoHardwareProfileKnown()
    {
        var engine = new RecommendationEngine();
        var matrix = engine.Generate(DefaultFleetResults(), Catalog, generatedAt: FixedStamp);
        Assert.All(matrix.Models.Values, m => Assert.All(m.Nodes, n => Assert.Null(n.VramMB)));
    }

    // ------------------------------------------------------------------
    //  Engine: selection scoring + tie-breaks
    // ------------------------------------------------------------------

    private static CandidateModel Model(string name, IReadOnlyList<UsageRole> roles, string architecture = "Dense", int nativeContext = 131_072) =>
        new(name, roles, architecture, 8_000_000_000, null, "q4", 4, 36, 8, 128, nativeContext, 32_768);

    [Fact]
    public void Generate_Scoring_HighestMaxCeilingWins_ThenTps_ThenCatalogOrder()
    {
        var catalog = new List<CandidateModel>
        {
            // Two candidates tagged to the same role (SeniorDeveloper).
            Model("small:7b", [UsageRole.SeniorDeveloper]),
            Model("big:14b", [UsageRole.SeniorDeveloper]),
            Model("sameA:7b", [UsageRole.SoftwareArchitect]),
            Model("sameB:7b", [UsageRole.SoftwareArchitect])
        };

        // Synthetic rows all clear the 128k eligibility floor (task #168).
        var results = new List<BenchmarkTargetResult>
        {
            new(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("small:7b", 131_072, 80.0),
                Row("big:14b", 131_072, 45.0),
                Row("big:14b", 163_840, 40.0),   // big wins: higher max ceiling (163 840 > 131 072)
                Row("sameA:7b", 131_072, 55.0),
                Row("sameB:7b", 131_072, 65.0)   // tie on ceiling (131 072) → sameB wins on tps (65 > 55)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, catalog, generatedAt: FixedStamp);
        Assert.Equal("big:14b", matrix.Roles["senior_developer"].Model);
        Assert.Equal(163_840, matrix.Roles["senior_developer"].RecommendedContextWindow);
        Assert.Equal("sameB:7b", matrix.Roles["software_architect"].Model);
    }

    [Fact]
    public void Generate_Scoring_TieOnCeilingAndTps_CatalogOrderWins()
    {
        var catalog = new List<CandidateModel>
        {
            Model("first:7b", [UsageRole.SeniorDeveloper]),
            Model("second:7b", [UsageRole.SeniorDeveloper])
        };
        var results = new List<BenchmarkTargetResult>
        {
            new(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("first:7b", 131_072, 55.0),
                Row("second:7b", 131_072, 55.0)   // full tie → catalog declaration order (first)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, catalog, generatedAt: FixedStamp);
        Assert.Equal("first:7b", matrix.Roles["senior_developer"].Model);
    }

    // ------------------------------------------------------------------
    //  Engine: exclusions
    // ------------------------------------------------------------------

    [Fact]
    public void Generate_RunningTargetsIgnored_NoViableNodesDropped_RoleAbsentWhenNoViableModel()
    {
        var results = new List<BenchmarkTargetResult>
        {
            // Running target: its ladder is incomplete → excluded entirely (its only viable
            // qwen row must not contribute).
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Running, FixedStamp, null,
            [
                Row("jetelain/Qwen3.8-27B:latest", 262_144, 99.0)
            ]),
            // Completed target: Qwen3.6-35B-A3B:q4 is fully non-viable (dropped), the dense
            // flagship is eligible on Aiserver only (131 072 @ 28.0 clears the 128k floor);
            // basic + junior have NO eligible MoE anywhere → the roles are ABSENT.
            new BenchmarkTargetResult(AiServer, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.6-35B-A3B:q4", 16_384, 10.0, viable: false, reason: "below-threshold"),
                Row("jetelain/Qwen3.8-27B:latest", 131_072, 28.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.False(matrix.Roles.ContainsKey("basic"));              // no eligible MoE anywhere
        Assert.False(matrix.Roles.ContainsKey("junior_developer"));   // no MoE data at all
        var qwen = matrix.Roles["agentic_chat"];
        Assert.Equal("jetelain/Qwen3.8-27B:latest", qwen.Model);
        Assert.Equal(131_072, qwen.RecommendedContextWindow);
        // The node list contains ONLY Aiserver (Desktop was Running; its 262 144 row is gone).
        Assert.Equal([AiServer], qwen.Nodes.Select(n => n.Target).ToList());
        // The Models index covers only the winners.
        Assert.Single(matrix.Models);
        Assert.True(matrix.Models.ContainsKey("jetelain/Qwen3.8-27B:latest"));
    }

    [Fact]
    public void Generate_ZeroTerminalResults_EmptyMatrix()
    {
        var results = new List<BenchmarkTargetResult>
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Running, FixedStamp, null,
            [
                Row("jetelain/Qwen3.8-27B:latest", 16_384, 30.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);
        Assert.Empty(matrix.Roles);
        Assert.Empty(matrix.Models);
        Assert.Equal(FixedStamp, matrix.GeneratedAt);
    }

    [Fact]
    public void Generate_GeneratedAtNullDefaultsToUtcNow()
    {
        var before = DateTimeOffset.UtcNow;
        var matrix = new RecommendationEngine().Generate(
            DefaultFleetResults(), Catalog, generatedAt: null);
        var after = DateTimeOffset.UtcNow;
        Assert.NotNull(matrix.GeneratedAt);
        Assert.True(matrix.GeneratedAt >= before && matrix.GeneratedAt <= after);
    }

    // ------------------------------------------------------------------
    //  Engine: fleet topologies (task #168, synthetic ladders anchored to the measured
    //  8 GB / 16 GB / 64 GB / 96 GB breakpoints)
    // ------------------------------------------------------------------

    [Fact]
    public void Generate_Fleet8Gb_Qwen36Q4OutranksFlintQ4_AcrossAllFiveRoles()
    {
        // 8 GB GPU + 64 GB RAM: dense Expert models are sizing-pruned, the Q8
        // Qwen3.6-35B-A3B:code peaks at 98 304 (the 131 072 row drops to 17.8 t/s) →
        // dropped by the 128k floor. Both Q4 MoEs (Qwen3.6-35B-A3B:q4 rank 6, Flint:q4 rank 8)
        // are ≥128k-eligible; Qwen3.6-35B-A3B:q4 outranks Flint:q4 across all 5 roles.
        // ZERO empty expert roles.
        var results = new List<BenchmarkTargetResult>
        {
            new("Gpu8", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                PrunedRow("jetelain/Qwen3.8-27B:latest"),
                PrunedRow("jetelain/Qwen3.8-27B:iq3"),
                Row("jetelain/Qwen3.6-35B-A3B:code", 32_768, 20.5),
                Row("jetelain/Qwen3.6-35B-A3B:code", 49_152, 20.4),
                Row("jetelain/Qwen3.6-35B-A3B:code", 65_536, 20.35),
                Row("jetelain/Qwen3.6-35B-A3B:code", 98_304, 20.3),
                Row("jetelain/Qwen3.6-35B-A3B:code", 131_072, 17.8, viable: false, reason: "below-threshold"),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 30.6),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 163_840, 23.5),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 196_608, 21.8),
                Row("jetelain/Flint:q4", 131_072, 22.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Qwen3.6-35B-A3B:q4", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);   // MoE ceiling = NativeContext
            Assert.Equal(["Gpu8"], r.Nodes.Select(n => n.Target).ToList());
        });

        // The floor-dropped Q8 model and lower-ranked Flint win NOTHING: no role value, no Models key.
        Assert.DoesNotContain(matrix.Roles.Values, r => r.Model == "jetelain/Qwen3.6-35B-A3B:code");
        Assert.False(matrix.Models.ContainsKey("jetelain/Qwen3.6-35B-A3B:code"));
        Assert.False(matrix.Models.ContainsKey("jetelain/Flint:q4"));
        Assert.Single(matrix.Models);
    }

    [Fact]
    public void Generate_Fleet8Gb_OnlyFlintQ4Eligible_FlintFallbackCoversAllFiveRoles()
    {
        // Same 8 GB fleet, when only Flint:q4 clears the 128k floor (e.g. non-Qwen fallback):
        // Flint:q4 covers all five roles gracefully.
        var results = new List<BenchmarkTargetResult>
        {
            new("Gpu8", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                PrunedRow("jetelain/Qwen3.8-27B:latest"),
                PrunedRow("jetelain/Qwen3.8-27B:iq3"),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 98_304, 24.0),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 18.5, viable: false, reason: "below-threshold"),
                Row("jetelain/Flint:q4", 131_072, 22.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Flint:q4", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);
        });
        Assert.Single(matrix.Models);
        Assert.True(matrix.Models.ContainsKey("jetelain/Flint:q4"));
    }

    [Fact]
    public void Generate_Fleet16Gb_Iq3BelowFloor_Qwen36CodeBeatsFlintQ8()
    {
        // 16 GB GPU + 64 GB RAM: Qwen3.8-27B:iq3 peaks at 49 152 (the 65 536 row drops to
        // 14.7 t/s) → floor-dropped; Qwen3.8-27B:latest is sizing-pruned; Qwen4 is absent.
        // Among eligible MoEs, Qwen3.6-35B-A3B:code (rank 5) beats Qwen3.6-35B-A3B:q4 (rank 6),
        // Flint:q8 (rank 7), and Flint:q4 (rank 8) across all five roles.
        var results = new List<BenchmarkTargetResult>
        {
            new("Gpu16", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.8-27B:iq3", 32_768, 45.0),
                Row("jetelain/Qwen3.8-27B:iq3", 49_152, 40.0),
                Row("jetelain/Qwen3.8-27B:iq3", 65_536, 14.7, viable: false, reason: "below-threshold"),
                PrunedRow("jetelain/Qwen3.8-27B:latest"),
                Row("jetelain/Qwen3.6-35B-A3B:code", 131_072, 55.0),
                Row("jetelain/Qwen3.6-35B-A3B:code", 163_840, 54.0),
                Row("jetelain/Flint:q8", 131_072, 44.0),
                Row("jetelain/Flint:q8", 163_840, 43.0),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 70.0),
                Row("jetelain/Flint:q4", 131_072, 45.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Qwen3.6-35B-A3B:code", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);
            Assert.Equal(["Gpu16"], r.Nodes.Select(n => n.Target).ToList());
        });
        Assert.Single(matrix.Models);
    }

    [Fact]
    public void Generate_Fleet64GbUnified_Qwen4Q4FlagshipMoeOutranksDenseExpert_AllFiveRoles()
    {
        // 64 GB unified memory node: Qwen4-35B-A3B:q8 is sizing-pruned (weights 60 266 MiB + KV
        // even at 32k = 60 650 MiB > 92% of 65 536 = 60 293.12 MiB → PrunedWeights); Qwen4-35B-A3B:q4
        // (rank 2, MoE) is eligible and outranks Qwen3.8-27B:latest (rank 3, Expert) across ALL
        // five roles, proving QualityRank governs expert roles rather than Expert > MoE staging.
        var results = new List<BenchmarkTargetResult>
        {
            new("Unified64", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                PrunedRow("jetelain/Qwen4-35B-A3B:q8"),
                Row("jetelain/Qwen4-35B-A3B:q4", 131_072, 36.1),
                Row("jetelain/Qwen4-35B-A3B:q4", 262_144, 34.0),
                Row("jetelain/Qwen3.8-27B:latest", 131_072, 24.5),
                Row("jetelain/Qwen3.8-27B:latest", 262_144, 23.0),
                Row("jetelain/Qwen3.8-27B:iq3", 262_144, 21.5),
                Row("jetelain/Qwen3.6-35B-A3B:code", 262_144, 40.0),
                Row("jetelain/Flint:q8", 262_144, 35.0),
                Row("jetelain/Qwen3.6-35B-A3B:q4", 262_144, 55.0),
                Row("jetelain/Flint:q4", 262_144, 50.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Qwen4-35B-A3B:q4", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);
            Assert.Equal(["Unified64"], r.Nodes.Select(n => n.Target).ToList());
        });
        Assert.Single(matrix.Models);
    }

    [Fact]
    public void Generate_Fleet32GbNodeWithoutQwen4_ExpertDenseWinsExpertRoles_MoeWinsBasicAndJunior()
    {
        // Node where Qwen4 does not fit/run, while Qwen3.8-27B:latest (rank 3, Expert) and
        // Qwen3.6-35B-A3B:code (rank 5, MoE) are both eligible:
        // basic & junior_developer are MoE-only → Qwen3.6-35B-A3B:code;
        // agentic_chat, software_architect, senior_developer → Qwen3.8-27B:latest (rank 3).
        var results = new List<BenchmarkTargetResult>
        {
            new("Gpu32", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.8-27B:latest", 131_072, 28.0),
                Row("jetelain/Qwen3.8-27B:iq3", 131_072, 32.0),
                Row("jetelain/Qwen3.6-35B-A3B:code", 131_072, 42.0),
                Row("jetelain/Flint:q8", 131_072, 35.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.Equal("jetelain/Qwen3.6-35B-A3B:code", matrix.Roles["basic"].Model);
        Assert.Equal("jetelain/Qwen3.6-35B-A3B:code", matrix.Roles["junior_developer"].Model);
        foreach (var alias in new[] { "agentic_chat", "software_architect", "senior_developer" })
        {
            Assert.Equal("jetelain/Qwen3.8-27B:latest", matrix.Roles[alias].Model);
            Assert.Equal(131_072, matrix.Roles[alias].RecommendedContextWindow);
        }
        Assert.Equal(2, matrix.Models.Count);
    }

    [Fact]
    public void Generate_Fleet96GbUnified_Qwen4Q8WinsAllFiveRoles()
    {
        // 96 GB unified node among Qwen/Flint models: Qwen4-35B-A3B:q4 (rank 4) fits and wins ALL five roles ahead of
        // Qwen4-35B-A3B:q8 (rank 5), Qwen3.8-27B:latest (rank 6), and Qwen3.6-35B-A3B:code (rank 8).
        var results = new List<BenchmarkTargetResult>
        {
            new("Unified96", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen4-35B-A3B:q8", 131_072, 25.5),
                Row("jetelain/Qwen4-35B-A3B:q8", 262_144, 24.9),
                Row("jetelain/Qwen4-35B-A3B:q4", 262_144, 36.1),
                Row("jetelain/Qwen3.8-27B:latest", 262_144, 25.0),
                Row("jetelain/Qwen3.8-27B:iq3", 262_144, 24.0),
                Row("jetelain/Qwen3.6-35B-A3B:code", 262_144, 50.0),
                Row("jetelain/Flint:q8", 262_144, 45.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Qwen4-35B-A3B:q4", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);
        });
        Assert.Single(matrix.Models);
        Assert.True(matrix.Models.ContainsKey("jetelain/Qwen4-35B-A3B:q4"));
    }

    [Fact]
    public void Generate_RoleListExclusion_Rank1WithoutAgenticChat_YieldsAgenticChatToRank2()
    {
        // Custom catalog pin: when rank-1 omits AgenticChat ([SoftwareArchitect, SeniorDeveloper]),
        // rank-1 wins software_architect + senior_developer while rank-2 wins agentic_chat.
        var customCatalog = new List<CandidateModel>
        {
            new("custom/architect-only:q4", [UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                "MoE", 80_000_000_000, 8_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 256, 262_144, 131_072,
                ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 1),
            new("custom/generalist:q4", [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
                "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 256, 262_144, 131_072,
                ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 2)
        };
        var results = new List<BenchmarkTargetResult>
        {
            new("Unified96", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("custom/architect-only:q4", 262_144, 30.0),
                Row("custom/generalist:q4", 262_144, 40.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, customCatalog, generatedAt: FixedStamp);

        Assert.Equal("custom/architect-only:q4", matrix.Roles["software_architect"].Model);
        Assert.Equal("custom/architect-only:q4", matrix.Roles["senior_developer"].Model);
        Assert.Equal("custom/generalist:q4", matrix.Roles["agentic_chat"].Model);
        Assert.Equal("custom/generalist:q4", matrix.Roles["basic"].Model);
        Assert.Equal("custom/generalist:q4", matrix.Roles["junior_developer"].Model);
        Assert.Equal(2, matrix.Models.Count);
    }

    [Fact]
    public void Generate_MixedFleet8GbPlus64Gb_WinnerNodesRestrictedToEligibleNodes()
    {
        // Mixed fleet: Qwen4-35B-A3B:q4 & Qwen3.8-27B:latest & Qwen3.6-35B-A3B:code are
        // ineligible on Gpu8 (pruned or below 128k floor) and eligible on Unified64 →
        // Qwen4-35B-A3B:q4 (rank 2) wins all roles with its Nodes list restricted to [Unified64];
        // lower-ranked Q4 MoEs (eligible on both nodes) never beat higher-quality models.
        var gpu8 = new BenchmarkTargetResult("Gpu8", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
        [
            PrunedRow("jetelain/Qwen4-35B-A3B:q8"),
            PrunedRow("jetelain/Qwen3.8-27B:latest"),
            PrunedRow("jetelain/Qwen3.8-27B:iq3"),
            Row("jetelain/Qwen3.6-35B-A3B:code", 32_768, 20.5),
            Row("jetelain/Qwen3.6-35B-A3B:code", 98_304, 20.3),
            Row("jetelain/Qwen3.6-35B-A3B:code", 131_072, 17.8, viable: false, reason: "below-threshold"),
            Row("jetelain/Qwen4-35B-A3B:q4", 98_304, 22.0),
            Row("jetelain/Qwen4-35B-A3B:q4", 131_072, 18.0, viable: false, reason: "below-threshold"),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 30.6),
            Row("jetelain/Flint:q4", 131_072, 22.0)
        ]);
        var unified64 = new BenchmarkTargetResult("Unified64", BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
        [
            PrunedRow("jetelain/Qwen4-35B-A3B:q8"),
            Row("jetelain/Qwen4-35B-A3B:q4", 131_072, 36.1),
            Row("jetelain/Qwen4-35B-A3B:q4", 262_144, 34.0),
            Row("jetelain/Qwen3.8-27B:latest", 131_072, 24.5),
            Row("jetelain/Qwen3.8-27B:latest", 262_144, 23.0),
            Row("jetelain/Qwen3.8-27B:iq3", 262_144, 21.5),
            Row("jetelain/Qwen3.6-35B-A3B:code", 262_144, 40.0),
            Row("jetelain/Flint:q8", 262_144, 35.0),
            Row("jetelain/Qwen3.6-35B-A3B:q4", 262_144, 55.0),
            Row("jetelain/Flint:q4", 262_144, 50.0)
        ]);

        var matrix = new RecommendationEngine().Generate([gpu8, unified64], Catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("jetelain/Qwen4-35B-A3B:q4", r.Model);
            Assert.Equal(["Unified64"], r.Nodes.Select(n => n.Target).ToList());
        });
        // Lower-ranked Q4 MoEs (eligible on both nodes) never win when Qwen4 is eligible.
        Assert.DoesNotContain(
            matrix.Roles.Values, r => r.Model is "jetelain/Qwen3.6-35B-A3B:q4" or "jetelain/Flint:q4");
    }

    [Fact]
    public void Generate_FloorBoundary_Exactly128kAtExactly20Tps_Eligible()
    {
        // Both boundaries are INCLUSIVE: exactly 131 072 tokens at exactly 20.0 t/s is viable
        // AND eligible (>= on both).
        var catalog = new[] { AllRoleMoe("edge/moe:q4") };
        var results = new List<BenchmarkTargetResult>
        {
            new(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("edge/moe:q4", 131_072, 20.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, catalog, generatedAt: FixedStamp);

        Assert.Equal(5, matrix.Roles.Count);
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("edge/moe:q4", r.Model);
            Assert.Equal(262_144, r.RecommendedContextWindow);   // MoE ceiling = NativeContext
            Assert.Equal(131_072, r.Nodes[0].BaselineContext);
            Assert.Equal(20.0, r.Nodes[0].TokensPerSecond);
        });
        Assert.Single(matrix.Models);
    }

    [Fact]
    public void Generate_FloorBoundary_CeilingBelow128k_Disqualified_AllRolesAbsent()
    {
        // The 131 072 row is non-viable (19.0 t/s < the 20.0 floor) and the largest viable
        // row (98 304) is below the 128k floor → the (model, node) pair is dropped → no role
        // is assignable → the matrix is empty.
        var catalog = new[] { AllRoleMoe("edge/moe:q4") };
        var results = new List<BenchmarkTargetResult>
        {
            new(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("edge/moe:q4", 98_304, 25.0),
                Row("edge/moe:q4", 131_072, 19.0, viable: false, reason: "below-threshold")
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, catalog, generatedAt: FixedStamp);

        Assert.Empty(matrix.Roles);
        Assert.Empty(matrix.Models);
    }

    // ------------------------------------------------------------------
    //  RoleAlias vocabulary
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(UsageRole.BasicModel, "basic")]
    [InlineData(UsageRole.AgenticChat, "agentic_chat")]
    [InlineData(UsageRole.SoftwareArchitect, "software_architect")]
    [InlineData(UsageRole.SeniorDeveloper, "senior_developer")]
    [InlineData(UsageRole.JuniorDeveloper, "junior_developer")]
    public void RoleAlias_ToAlias_CanonicalSnakeCase(UsageRole role, string alias)
    {
        Assert.Equal(alias, RoleAlias.ToAlias(role));
    }

    [Theory]
    [InlineData("senior_developer", UsageRole.SeniorDeveloper)]
    [InlineData("Software_Architect", UsageRole.SoftwareArchitect)]
    [InlineData("BASIC", UsageRole.BasicModel)]
    public void RoleAlias_TryFromAlias_OrdinalIgnoreCase(string alias, UsageRole role)
    {
        Assert.True(RoleAlias.TryFromAlias(alias, out var parsed));
        Assert.Equal(role, parsed);
    }

    [Theory]
    [InlineData("qwen3.8:27b")] // a model name that is NOT a role alias
    [InlineData("nonexistent_role")]
    [InlineData("")]
    [InlineData(null)]
    public void RoleAlias_TryFromAlias_NonAlias_ReturnsFalse(string? alias)
    {
        Assert.False(RoleAlias.TryFromAlias(alias, out _));
    }

    // ------------------------------------------------------------------
    //  Task #184: SSD engram offloading — UseMmap propagation, alias/flag pairing,
    //  role-tiered RAM-resident preference (AC 1 / AC 9 / AC 10)
    // ------------------------------------------------------------------

    [Fact]
    public void Generate_CeilingRowUseMmap_PropagatesToNodeProfile_PlainAliasUnchanged()
    {
        // AC 1: the ceiling benchmark row's use_mmap latch (PR 2) rides the node profile;
        // the alias NAME stays the plain {name}:{tag}-{ctx}k shape (no -mmap suffix).
        var model = AllRoleMoe("engram/moe:q4");
        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q4", 65_536, 50.0),
                Row("engram/moe:q4", 131_072, 30.0, useMmap: true) // the ceiling row (latched)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, [model], generatedAt: FixedStamp);

        var node = Assert.Single(matrix.Models["engram/moe:q4"].Nodes);
        Assert.True(node.UseMmap);                        // ceiling-row flag propagates
        Assert.Equal("engram/moe:q4-128k", node.Alias);  // plain alias — NO -mmap suffix
        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.True(r.UseMmap);                       // role flag pairs with the alias node
            Assert.Equal("engram/moe:q4-128k", r.Alias);
        });
    }

    [Fact]
    public void Generate_RoleUseMmap_FlagOfAliasContextNode_FirstInFleetOrderAmongTies()
    {
        // AC 1 (pairing): RoleRecommendation.UseMmap is the flag of the node SUPPLYING the
        // role alias context — NOT "any node with the flag". Two nodes, different alias
        // contexts: the mmap node (Desktop, 131k) does NOT supply the role alias (Aiserver,
        // 262k does) → the role flag is false even though a winner node carries the flag.
        var model = AllRoleMoe("engram/moe:q4");
        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q4", 131_072, 40.0, useMmap: true)
            ]),
            new BenchmarkTargetResult(AiServer, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q4", 262_144, 35.0, useMmap: false)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, [model], generatedAt: FixedStamp);

        Assert.All(matrix.Roles.Values, r =>
        {
            Assert.Equal("engram/moe:q4-256k", r.Alias); // Aiserver supplies the alias context
            Assert.False(r.UseMmap);                     // …so the role flag is Aiserver's (false)
        });
        var desktopNode = matrix.Models["engram/moe:q4"].Nodes[0];
        var aiserverNode = matrix.Models["engram/moe:q4"].Nodes[1];
        Assert.Equal(Desktop, desktopNode.Target);
        Assert.True(desktopNode.UseMmap);                // per-node flags stay authoritative
        Assert.Equal(AiServer, aiserverNode.Target);
        Assert.False(aiserverNode.UseMmap);

        // Tie case: BOTH nodes at the same alias context → the FIRST in fleet order supplies
        // the flag (Desktop first → true); reversing the fleet order flips it.
        var tieResults = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q4", 131_072, 40.0, useMmap: true)
            ]),
            new BenchmarkTargetResult(AiServer, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q4", 131_072, 35.0, useMmap: false)
            ])
        };
        var tieMatrix = new RecommendationEngine().Generate(tieResults, [model], generatedAt: FixedStamp);
        Assert.All(tieMatrix.Roles.Values, r => Assert.True(r.UseMmap));

        var reversedMatrix = new RecommendationEngine().Generate([tieResults[1], tieResults[0]], [model], generatedAt: FixedStamp);
        Assert.All(reversedMatrix.Roles.Values, r => Assert.False(r.UseMmap));
    }

    [Fact]
    public void Generate_MixedMmapFixture_BasicAndJuniorPreferRamResident_ExpertRolesTakeQualityRank()
    {
        // AC 9 (normative fixture): q4 (QualityRank 2) row UseMmap=false vs q8 (QualityRank 1)
        // row UseMmap=true, both eligible (131 072 = exactly the floor), single target.
        // BasicModel / JuniorDeveloper resolve to the RAM-RESIDENT q4 (the UseMmap key is the
        // FIRST comparator key — ahead of QualityRank); the expert roles get no UseMmap key
        // and resolve to q8 by QualityRank.
        var q8 = RankedMoe("engram/moe:q8", qualityRank: 1, "q8");
        var q4 = RankedMoe("engram/moe:q4", qualityRank: 2, "q4");
        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q8", 131_072, 40.0, useMmap: true),
                Row("engram/moe:q4", 131_072, 45.0, useMmap: false)
            ])
        };

        // Declaration order q8-first AND q4-first must both yield the same winners.
        foreach (var catalog in new[] { new[] { q8, q4 }, new[] { q4, q8 } })
        {
            var matrix = new RecommendationEngine().Generate(results, catalog, generatedAt: FixedStamp);

            Assert.Equal(5, matrix.Roles.Count);
            Assert.Equal("engram/moe:q4", matrix.Roles[RoleAlias.Basic].Model);
            Assert.Equal("engram/moe:q4", matrix.Roles[RoleAlias.JuniorDeveloper].Model);
            Assert.Equal("engram/moe:q8", matrix.Roles[RoleAlias.AgenticChat].Model);
            Assert.Equal("engram/moe:q8", matrix.Roles[RoleAlias.SoftwareArchitect].Model);
            Assert.Equal("engram/moe:q8", matrix.Roles[RoleAlias.SeniorDeveloper].Model);

            // The role flags pair with the winners: basic/junior → q4 (false), expert → q8 (true).
            Assert.False(matrix.Roles[RoleAlias.Basic].UseMmap);
            Assert.False(matrix.Roles[RoleAlias.JuniorDeveloper].UseMmap);
            Assert.True(matrix.Roles[RoleAlias.AgenticChat].UseMmap);
            Assert.True(matrix.Roles[RoleAlias.SoftwareArchitect].UseMmap);
            Assert.True(matrix.Roles[RoleAlias.SeniorDeveloper].UseMmap);
        }
    }

    [Fact]
    public void Generate_NoMmapFlags_ComparatorUnchanged_RamPreferenceIsNoOp()
    {
        // Regression guard: with NO UseMmap flags anywhere the task #184 first key is a no-op
        // (candidateMmap == winnerMmap == false) — the #168 QualityRank outcome is unchanged.
        var q8 = RankedMoe("engram/moe:q8", qualityRank: 1, "q8");
        var q4 = RankedMoe("engram/moe:q4", qualityRank: 2, "q4");
        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("engram/moe:q8", 131_072, 40.0),
                Row("engram/moe:q4", 131_072, 45.0)
            ])
        };

        var matrix = new RecommendationEngine().Generate(results, [q8, q4], generatedAt: FixedStamp);

        Assert.All(matrix.Roles.Values, r => Assert.Equal("engram/moe:q8", r.Model));
        Assert.All(matrix.Roles.Values, r => Assert.False(r.UseMmap));
    }

    [Fact]
    public void FleetRecommendations_Json_UseMmapOmittedWhenFalse_RoundTripsWhenTrue_LegacyDefaults()
    {
        // AC 10 (mixed-version wire): WhenWritingDefault omits useMmap when false (legacy
        // payloads/clients unaffected); true survives the round-trip; a legacy JSON without
        // the key deserializes to the default false.
        var profile = new NodeRoleProfile(Desktop, 49_152, null, 33.0, 16_384, "qwen3.8:27b-48k");
        var json = JsonSerializer.Serialize(profile, OllamaRouterJsonSerializerContext.Default.NodeRoleProfile);
        Assert.Null(JsonNode.Parse(json)!["useMmap"]); // WhenWritingDefault: omitted when false

        var mmapProfile = profile with { UseMmap = true };
        var mmapJson = JsonSerializer.Serialize(mmapProfile, OllamaRouterJsonSerializerContext.Default.NodeRoleProfile);
        Assert.True((bool)JsonNode.Parse(mmapJson)!["useMmap"]!);
        var roundTripped = JsonSerializer.Deserialize(mmapJson, OllamaRouterJsonSerializerContext.Default.NodeRoleProfile);
        Assert.True(roundTripped!.UseMmap);

        var legacy = JsonSerializer.Deserialize(
            """{"target":"Desktop","contextCeiling":49152,"tokensPerSecond":33.0}""",
            OllamaRouterJsonSerializerContext.Default.NodeRoleProfile);
        Assert.NotNull(legacy);
        Assert.False(legacy!.UseMmap); // legacy payloads deserialize to the default false

        // RoleRecommendation: same WhenWritingDefault behavior.
        var role = new RoleRecommendation(RoleAlias.Basic, "m", 131_072, "d", [profile]);
        var roleJson = JsonSerializer.Serialize(role, OllamaRouterJsonSerializerContext.Default.RoleRecommendation);
        Assert.Null(JsonNode.Parse(roleJson)!["useMmap"]);
    }

    // ------------------------------------------------------------------
    //  Store: fail-soft load + activation
    // ------------------------------------------------------------------

    private FleetRecommendations SampleMatrix() => new(
        FixedStamp,
        new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase)
        {
            ["senior_developer"] = new RoleRecommendation(
                "senior_developer", "qwen3.8:27b", 262_144, "desc",
                [
                    new NodeRoleProfile(Desktop, 49_152, null, 33.0, 16_384, "qwen3.8:27b-48k"),
                    new NodeRoleProfile(AiServer, 262_144, null, 22.5, 98_304, "qwen3.8:27b-256k")
                ],
                Alias: "qwen3.8:27b-256k")
        },
        new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["qwen3.8:27b"] = new ModelNodeProfile(
                "qwen3.8:27b", "Dense", 131_072, "q4",
                [
                    new NodeRoleProfile(Desktop, 49_152, null, 33.0, 16_384, "qwen3.8:27b-48k"),
                    new NodeRoleProfile(AiServer, 262_144, null, 22.5, 98_304, "qwen3.8:27b-256k")
                ])
        });

    private sealed class TempFile : IDisposable
    {
        public TempFile()
        {
            var tempDir = System.IO.Directory.CreateTempSubdirectory("recstore-").FullName;
            Path = System.IO.Path.Combine(tempDir, "recommended.json");
        }
        public string Path { get; }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(System.IO.Path.GetDirectoryName(Path)!, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public void Store_MissingFile_EmptyMatrix_NoThrow()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        Assert.Empty(store.GetMatrix().Roles);
        Assert.Empty(store.GetMatrix().Models);
        Assert.Null(store.GetMatrix().GeneratedAt);
        Assert.Null(store.GetRole("senior_developer"));
        Assert.False(store.TryActivateFromFile(out var matrix));
        Assert.Empty(matrix.Models);
    }

    [Fact]
    public void Store_CorruptFile_EmptyMatrix_NoThrow()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, "{ not valid json !!!!!");
        var store = new RecommendationStore(file.Path);
        Assert.Empty(store.GetMatrix().Roles);
        Assert.False(store.TryActivateFromFile(out _));
    }

    [Fact]
    public void Store_Activate_SwapsAtomically()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        var matrix = SampleMatrix();
        store.Activate(matrix);

        Assert.Same(matrix, store.GetMatrix());
        Assert.NotNull(store.GetRole("SENIOR_DEVELOPER")); // alias lookup is case-insensitive
        Assert.Null(store.GetRole("junior_developer"));    // absent role
    }

    [Fact]
    public void Store_TryGetNodeContextCeiling_TagStrippedAndCaseInsensitiveMatching()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(SampleMatrix());

        // Exact native name, tag-stripped and case variants all resolve.
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "qwen3.8:27b", out var exact));
        Assert.Equal(49_152, exact);
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "qwen3.8", out var stripped));
        Assert.Equal(49_152, stripped);
        Assert.True(store.TryGetNodeContextCeiling("DESKTOP", "QWEN3.8:27B", out var caseless));
        Assert.Equal(49_152, caseless);

        // Unknown (model, node) pairs → false (fail-open).
        Assert.False(store.TryGetNodeContextCeiling("Desktop", "gemma4:e4b", out _));
        Assert.False(store.TryGetNodeContextCeiling("Nope", "qwen3.8:27b", out _));
        Assert.False(store.TryGetNodeContextCeiling("desktop ", "qwen3.8:27b", out int ceilingMiss)); // not a real target name
        Assert.Equal(0, ceilingMiss);
    }

    [Fact]
    public void Store_TryGetNodeUseMmap_MatchesCeilingMatchingSemantics_FailOpen()
    {
        // Task #184: the runtime-injection lookup mirrors TryGetNodeContextCeiling's normalize
        // + OrdinalIgnoreCase matching; false (fail-open) for every miss shape.
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(new FleetRecommendations(
            FixedStamp,
            new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["qwen3.8:27b"] = new ModelNodeProfile(
                    "qwen3.8:27b", "Dense", 131_072, "q4",
                    [
                        new NodeRoleProfile(Desktop, 49_152, null, 33.0, 16_384, "qwen3.8:27b-48k", UseMmap: true),
                        new NodeRoleProfile(AiServer, 262_144, null, 22.5, 98_304, "qwen3.8:27b-256k")
                    ])
            }));

        Assert.True(store.TryGetNodeUseMmap("Desktop", "qwen3.8:27b"));   // exact native name
        Assert.True(store.TryGetNodeUseMmap("desktop", "QWEN3.8"));       // case + tag-strip variants
        Assert.False(store.TryGetNodeUseMmap("Aiserver", "qwen3.8:27b")); // node present, flag false
        Assert.False(store.TryGetNodeUseMmap("Nope", "qwen3.8:27b"));     // unknown target
        Assert.False(store.TryGetNodeUseMmap("Desktop", "gemma4:e4b"));   // unknown model
        Assert.False(store.TryGetNodeUseMmap("", "qwen3.8:27b"));         // blank target
        Assert.False(store.TryGetNodeUseMmap("Desktop", " "));            // blank model
        Assert.False(store.TryGetNodeUseMmap("desktop ", "qwen3.8:27b")); // target is NOT trimmed (fail-open)

        // Inactive store (no file → empty matrix) → fail-open false.
        using var emptyFile = new TempFile();
        var inactive = new RecommendationStore(emptyFile.Path);
        Assert.False(inactive.TryGetNodeUseMmap("Desktop", "qwen3.8:27b"));
    }

    // ------------------------------------------------------------------
    //  Task #211: multi-quant family resolution (the flagship scenario —
    //  jetelain/Qwen4-35B-A3B:q4 RAM-resident + :q8 SSD-mmap)
    // ------------------------------------------------------------------

    /// <summary>
    /// The multi-quant family fixture mirroring the engine's insertion order — <c>:q4</c>
    /// registered FIRST (the BasicModel role win under the role-tiered comparator):
    /// <c>:q4</c> Desktop ceiling 131_072 / UseMmap false, alias <c>…:q4-128k</c>;
    /// <c>:q8</c> Desktop ceiling 65_536 / UseMmap true, alias <c>…:q8-64k</c>.
    /// </summary>
    private static FleetRecommendations MultiQuantMatrix() => new(
        FixedStamp,
        new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["jetelain/Qwen4-35B-A3B:q4"] = new ModelNodeProfile(
                "jetelain/Qwen4-35B-A3B:q4", "MoE", 131_072, "q4",
                [
                    new NodeRoleProfile(Desktop, 131_072, null, 33.0, 16_384, "jetelain/Qwen4-35B-A3B:q4-128k", UseMmap: false)
                ]),
            ["jetelain/Qwen4-35B-A3B:q8"] = new ModelNodeProfile(
                "jetelain/Qwen4-35B-A3B:q8", "MoE", 131_072, "q8",
                [
                    new NodeRoleProfile(Desktop, 65_536, null, 22.5, 16_384, "jetelain/Qwen4-35B-A3B:q8-64k", UseMmap: true)
                ])
        });

    [Fact]
    public void Store_MultiQuantFamily_ExactTagLookup_ResolvesCorrectQuantization()
    {
        // The core regression (task #211): with BOTH quants in the matrix (:q4 inserted
        // first), every lookup for :q8 must resolve the :q8 profile — not the :q4 one.
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(MultiQuantMatrix());

        Assert.True(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q8"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q8", out var q8Ceiling));
        Assert.Equal(65_536, q8Ceiling);
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q8", out var q8Profile));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q8", q8Profile!.Model);

        // No cross-contamination in the other direction: :q4 keeps its own profile.
        Assert.False(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q4"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q4", out var q4Ceiling));
        Assert.Equal(131_072, q4Ceiling);
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q4", out var q4Profile));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q4", q4Profile!.Model);

        // Unknown model / unknown target / blank inputs → fail-open unchanged.
        Assert.False(store.TryGetModelProfile("gemma4:e4b", out var unknownModel));
        Assert.Null(unknownModel);
        Assert.False(store.TryGetNodeContextCeiling("Nope", "jetelain/Qwen4-35B-A3B:q8", out _));
        Assert.False(store.TryGetNodeUseMmap("", "jetelain/Qwen4-35B-A3B:q8"));
        Assert.False(store.TryGetModelProfile(" ", out var blankProfile));
        Assert.Null(blankProfile);
    }

    [Fact]
    public void Store_MultiQuantFamily_NodeAliasAndSuffixStrip_ResolveTaggedQuantization()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(MultiQuantMatrix());

        // 2a: node context-alias match (:q8-64k is the :q8 node's alias).
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q8-64k", out var viaAlias));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q8", viaAlias!.Model);
        Assert.True(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q8-64k"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q8-64k", out var aliasCeiling));
        Assert.Equal(65_536, aliasCeiling);

        // 2b: single suffix-strip — :q8-128k matches NO node alias; stripping the -128k
        //     suffix must land on the :q8 key (the base quant is preserved).
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q8-128k", out var viaStrip));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q8", viaStrip!.Model);
        Assert.True(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q8-128k"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q8-128k", out var stripCeiling));
        Assert.Equal(65_536, stripCeiling);

        // The :q4 alias stays independent (its own profile, UseMmap false).
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q4-128k", out var q4Alias));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q4", q4Alias!.Model);
        Assert.False(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q4-128k"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q4-128k", out var q4AliasCeiling));
        Assert.Equal(131_072, q4AliasCeiling);

        // A double-suffix query (no exact key after ONE strip) → fail-open, no recursion.
        Assert.False(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q8-64k-128k", out var doubleStrip));
        Assert.Null(doubleStrip);
    }

    [Fact]
    public void Store_MultiQuantFamily_CaseInsensitiveAndTaglessOptionAFallback()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(MultiQuantMatrix());

        // Case variants resolve to the same (OrdinalIgnoreCase) profiles.
        Assert.True(store.TryGetNodeUseMmap("desktop", "JETELAIN/QWEN4-35B-A3B:Q8"));
        Assert.True(store.TryGetNodeContextCeiling("DESKTOP", "Jetelain/qwen4-35b-a3b:Q8", out var caseCeiling));
        Assert.Equal(65_536, caseCeiling);
        Assert.True(store.TryGetModelProfile("JETELAIN/QWEN4-35B-A3B:Q8", out var caseProfile));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q8", caseProfile!.Model);

        // Option A (maintainer decision 2026-12-09): a TAGLESS query over an ambiguous
        // multi-quant family always falls back to the first-inserted family member (:q4).
        Assert.True(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B", out var taglessProfile));
        Assert.Equal("jetelain/Qwen4-35B-A3B:q4", taglessProfile!.Model);
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B", out var taglessCeiling));
        Assert.Equal(131_072, taglessCeiling);
        Assert.False(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B")); // :q4's UseMmap

        // A TAGGED miss (:q9) over the multi-member family → fail-open (never the wrong quant).
        Assert.False(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q9", out var q9Profile));
        Assert.Null(q9Profile);
        Assert.False(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q9", out var q9Ceiling));
        Assert.Equal(0, q9Ceiling);
        Assert.False(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q9"));
    }

    [Fact]
    public void Store_SingleMemberFamily_TaggedMiss_ResolvesViaFallback_StatusQuo()
    {
        // A tagged miss over a SINGLE-member family still resolves via the normalize
        // fallback (status quo — the guard only applies to multi-member families).
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        store.Activate(new FleetRecommendations(
            FixedStamp,
            new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["qwen3.8:27b"] = new ModelNodeProfile(
                    "qwen3.8:27b", "Dense", 131_072, "q4",
                    [
                        new NodeRoleProfile(Desktop, 49_152, null, 33.0, 16_384, "qwen3.8:27b-48k", UseMmap: true)
                    ])
            }));

        Assert.True(store.TryGetModelProfile("qwen3.8:99b", out var profile));
        Assert.Equal("qwen3.8:27b", profile!.Model);
        Assert.True(store.TryGetNodeUseMmap("Desktop", "qwen3.8:99b"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "qwen3.8:99b", out var ceiling));
        Assert.Equal(49_152, ceiling);
    }

    [Fact]
    public void Store_MultiQuantFamily_PersistedReload_PreservesPerQuantResolution()
    {
        // Determinism: the JSON round-trip (dictionary insertion order) keeps the
        // :q4-first order, so lookups resolve identically after a file reload.
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        File.WriteAllText(file.Path, JsonSerializer.Serialize(MultiQuantMatrix(), OllamaRouterJsonSerializerContext.Default.FleetRecommendations));

        Assert.True(store.TryActivateFromFile(out _));
        Assert.True(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q8"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q8", out var q8Ceiling));
        Assert.Equal(65_536, q8Ceiling);
        Assert.False(store.TryGetNodeUseMmap("Desktop", "jetelain/Qwen4-35B-A3B:q4"));
        Assert.True(store.TryGetNodeContextCeiling("Desktop", "jetelain/Qwen4-35B-A3B:q4", out var q4Ceiling));
        Assert.Equal(131_072, q4Ceiling);
        Assert.False(store.TryGetModelProfile("jetelain/Qwen4-35B-A3B:q9", out var q9));
        Assert.Null(q9);
    }

    [Fact]
    public void Store_TryActivateFromFile_ReloadsPersistedMatrix()
    {
        using var file = new TempFile();
        var store = new RecommendationStore(file.Path);
        var matrix = SampleMatrix();
        File.WriteAllText(file.Path, JsonSerializer.Serialize(matrix, OllamaRouterJsonSerializerContext.Default.FleetRecommendations));

        Assert.True(store.TryActivateFromFile(out var reloaded));
        Assert.Equal(FixedStamp, reloaded.GeneratedAt);
        Assert.Equal(262_144, store.GetMatrix().Roles["senior_developer"].RecommendedContextWindow);
        Assert.True(store.TryGetNodeContextCeiling("Aiserver", "qwen3.8", out var ceiling));
        Assert.Equal(262_144, ceiling);
    }

    // ------------------------------------------------------------------
    //  JSON round-trip through the source-generated context
    // ------------------------------------------------------------------

    [Fact]
    public void FleetRecommendations_JsonRoundTrip_FieldForFieldEqual()
    {
        var matrix = SampleMatrix();
        var json = JsonSerializer.Serialize(matrix, OllamaRouterJsonSerializerContext.Default.FleetRecommendations);
        var roundTripped = JsonSerializer.Deserialize(json, OllamaRouterJsonSerializerContext.Default.FleetRecommendations);

        Assert.NotNull(roundTripped);
        Assert.Equal(matrix.GeneratedAt, roundTripped!.GeneratedAt);
        Assert.Equal(matrix.Roles.Count, roundTripped.Roles.Count);
        foreach (var (alias, role) in matrix.Roles)
        {
            var parsed = roundTripped.Roles[alias];
            Assert.Equal(role.Role, parsed.Role);
            Assert.Equal(role.Model, parsed.Model);
            Assert.Equal(role.RecommendedContextWindow, parsed.RecommendedContextWindow);
            Assert.Equal(role.Description, parsed.Description);
            Assert.Equal(role.Nodes.Count, parsed.Nodes.Count);
            for (var i = 0; i < role.Nodes.Count; i++)
            {
                Assert.Equal(role.Nodes[i].Target, parsed.Nodes[i].Target);
                Assert.Equal(role.Nodes[i].ContextCeiling, parsed.Nodes[i].ContextCeiling);
                Assert.Equal(role.Nodes[i].BaselineContext, parsed.Nodes[i].BaselineContext);
                Assert.Equal(role.Nodes[i].TokensPerSecond, parsed.Nodes[i].TokensPerSecond);
                Assert.Equal(role.Nodes[i].VramMB, parsed.Nodes[i].VramMB);
                // Task #181: the alias field survives the round-trip (role + per-node).
                Assert.Equal(role.Alias, parsed.Alias);
                Assert.Equal(role.Nodes[i].Alias, parsed.Nodes[i].Alias);
            }
        }

        foreach (var (model, profile) in matrix.Models)
        {
            var parsed = roundTripped.Models[model];
            Assert.Equal(profile.Model, parsed.Model);
            Assert.Equal(profile.Architecture, parsed.Architecture);
            Assert.Equal(profile.NativeContext, parsed.NativeContext);
            Assert.Equal(profile.Quantization, parsed.Quantization);
            Assert.Equal(profile.Nodes.Count, parsed.Nodes.Count);
        }
    }

    [Fact]
    public void FleetRecommendations_LegacyJsonWithoutAlias_DeserializesWithNullAliases()
    {
        // Task #181 (backward compatibility): a pre-existing recommended.json written BEFORE
        // the alias fields existed (no "alias" properties anywhere, baselineContext omitted)
        // still loads cleanly through the source-generated context with Alias == null.
        const string legacyJson =
            """
            {
              "generatedAt": "2026-11-11T12:00:00+00:00",
              "roles": {
                "senior_developer": {
                  "role": "senior_developer",
                  "model": "qwen3.8:27b",
                  "recommendedContextWindow": 262144,
                  "description": "desc",
                  "nodes": [
                    { "target": "Desktop", "contextCeiling": 49152, "tokensPerSecond": 33.0, "vramMB": 16384 }
                  ]
                }
              },
              "models": {
                "qwen3.8:27b": {
                  "model": "qwen3.8:27b",
                  "architecture": "Dense",
                  "nativeContext": 131072,
                  "quantization": "q4",
                  "nodes": [
                    { "target": "Desktop", "contextCeiling": 49152, "tokensPerSecond": 33.0, "vramMB": 16384 }
                  ]
                }
              }
            }
            """;

        var matrix = JsonSerializer.Deserialize(legacyJson, OllamaRouterJsonSerializerContext.Default.FleetRecommendations);

        Assert.NotNull(matrix);
        Assert.NotNull(matrix!.GeneratedAt);
        var role = matrix.Roles["senior_developer"];
        Assert.Equal("qwen3.8:27b", role.Model);
        Assert.Null(role.Alias);
        Assert.Null(role.Nodes[0].Alias);
        Assert.Null(role.Nodes[0].BaselineContext);
        Assert.Equal(49_152, role.Nodes[0].ContextCeiling);
        Assert.Null(matrix.Models["qwen3.8:27b"].Nodes[0].Alias);
    }

    // ------------------------------------------------------------------
    //  Non-offloadable MoE + externalized roleFamilyPreference
    // ------------------------------------------------------------------

    [Fact]
    public void Generate_NonOffloadableMoe_UsesStrictCeilingAndNullBaseline()
    {
        var engine = new RecommendationEngine();
        var nonOffloadMoe = new CandidateModel(
            "jetelain/Inkling-2-Mini:q4",
            [UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
            "MoE", 26_200_000_000, 5_400_000_000, "UD-Q4_K_XL", 4, 24, 2, 128, 262_144, 16_384,
            ModelClass: CandidateModelClass.MoE,
            AllowCpuOffload: false,
            Family: "Inkling-2-Mini",
            QualityRank: 4);

        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Inkling-2-Mini:q4", 131_072, 35.0),
                Row("jetelain/Inkling-2-Mini:q4", 163_840, 12.0, viable: false, reason: "below-threshold")
            ])
        };

        var matrix = engine.Generate(results, [nonOffloadMoe], generatedAt: FixedStamp);
        var modelProfile = matrix.Models["jetelain/Inkling-2-Mini:q4"];
        var node = Assert.Single(modelProfile.Nodes);
        Assert.Equal(131_072, node.ContextCeiling); // strict ceiling — NOT 262,144 NativeContext
        Assert.Null(node.BaselineContext);
        Assert.Equal(131_072, matrix.Roles["agentic_chat"].RecommendedContextWindow);
    }

    [Fact]
    public void Generate_CustomRoleFamilyPreference_OverridesDefaultTieBreak()
    {
        var engine = new RecommendationEngine();
        var qwen36 = new CandidateModel(
            "jetelain/Qwen3.6-35B-A3B:q4",
            [UsageRole.BasicModel, UsageRole.AgenticChat],
            "MoE", 35_000_000_000, 3_200_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 65_536,
            ModelClass: CandidateModelClass.MoE,
            AllowCpuOffload: true,
            Family: "Qwen3.6-35B-A3B",
            QualityRank: 5);
        var qwen4 = new CandidateModel(
            "jetelain/Qwen4-35B-A3B:q4",
            [UsageRole.BasicModel, UsageRole.AgenticChat],
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 40, 2, 256, 262_144, 114_688,
            ModelClass: CandidateModelClass.MoE,
            AllowCpuOffload: true,
            Family: "Qwen4-35B-A3B",
            QualityRank: 5);

        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 45.0),
                Row("jetelain/Qwen4-35B-A3B:q4", 131_072, 30.0)
            ])
        };

        var customPref = new Dictionary<UsageRole, IReadOnlyList<string>>
        {
            [UsageRole.BasicModel] = ["Qwen4-35B-A3B", "Qwen3.6-35B-A3B"],
            [UsageRole.AgenticChat] = ["Qwen3.6-35B-A3B", "Qwen4-35B-A3B"]
        };

        var matrix = engine.Generate(results, [qwen36, qwen4], generatedAt: FixedStamp, roleFamilyPreference: customPref);
        Assert.Equal("jetelain/Qwen4-35B-A3B:q4", matrix.Roles["basic"].Model);
        Assert.Equal("jetelain/Qwen3.6-35B-A3B:q4", matrix.Roles["agentic_chat"].Model);
    }

    [Fact]
    public void Generate_UnrankedCandidate_LosesToPositiveQualityRank_AndTiesWithOtherUnranked()
    {
        var engine = new RecommendationEngine();
        var allRoles = new[]
        {
            UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
            UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper
        };

        // Part A: unranked candidate (QualityRank: 0, higher TPS, declared first) must lose to
        // an explicitly ranked candidate (QualityRank: 8, lower TPS, declared second).
        var unrankedFirst = new CandidateModel(
            "custom/unranked-fast:q4", allRoles,
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 0);
        var rankedEight = new CandidateModel(
            "custom/ranked-eight:q4", allRoles,
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 8);

        var resultsA = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("custom/unranked-fast:q4", 262_144, 80.0),
                Row("custom/ranked-eight:q4", 262_144, 30.0)
            ])
        };

        var matrixA = engine.Generate(resultsA, [unrankedFirst, rankedEight], generatedAt: FixedStamp);
        Assert.Equal(5, matrixA.Roles.Count);
        Assert.All(matrixA.Roles.Values, r => Assert.Equal("custom/ranked-eight:q4", r.Model));

        // Part B: two unranked candidates (QualityRank: 0) tie on rank and break on TPS.
        var unrankedSlow = new CandidateModel(
            "custom/unranked-slow:q4", allRoles,
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 0);
        var unrankedFaster = new CandidateModel(
            "custom/unranked-faster:q4", allRoles,
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 0);

        var resultsB = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("custom/unranked-slow:q4", 262_144, 30.0),
                Row("custom/unranked-faster:q4", 262_144, 60.0)
            ])
        };

        var matrixB = engine.Generate(resultsB, [unrankedSlow, unrankedFaster], generatedAt: FixedStamp);
        Assert.Equal(5, matrixB.Roles.Count);
        Assert.All(matrixB.Roles.Values, r => Assert.Equal("custom/unranked-faster:q4", r.Model));
    }

    [Fact]
    public void Generate_BasicAndJuniorSafetyNet_ExcludesExpertModelEvenWhenTaggedAndHigherRanked()
    {
        var engine = new RecommendationEngine();
        var allRoles = new[]
        {
            UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
            UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper
        };

        var expertRank1 = new CandidateModel(
            "custom/expert-all-roles:latest", allRoles,
            "Dense", 27_800_000_000, null, "UD-Q4_K_XL", 4, 65, 4, 256, 262_144, 131_072,
            ModelClass: CandidateModelClass.Expert, AllowCpuOffload: false, QualityRank: 1);
        var moeRank2 = new CandidateModel(
            "custom/moe-all-roles:q4", allRoles,
            "MoE", 35_000_000_000, 3_000_000_000, "UD-Q4_K_XL", 4, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true, QualityRank: 2);

        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("custom/expert-all-roles:latest", 262_144, 30.0),
                Row("custom/moe-all-roles:q4", 262_144, 50.0)
            ])
        };

        var matrix = engine.Generate(results, [expertRank1, moeRank2], generatedAt: FixedStamp);
        Assert.Equal("custom/moe-all-roles:q4", matrix.Roles["basic"].Model);
        Assert.Equal("custom/moe-all-roles:q4", matrix.Roles["junior_developer"].Model);
        Assert.Equal("custom/expert-all-roles:latest", matrix.Roles["agentic_chat"].Model);
        Assert.Equal("custom/expert-all-roles:latest", matrix.Roles["software_architect"].Model);
        Assert.Equal("custom/expert-all-roles:latest", matrix.Roles["senior_developer"].Model);

        // With ONLY the Expert model in the catalog, basic and junior_developer remain absent.
        var expertOnlyMatrix = engine.Generate(results, [expertRank1], generatedAt: FixedStamp);
        Assert.False(expertOnlyMatrix.Roles.ContainsKey("basic"));
        Assert.False(expertOnlyMatrix.Roles.ContainsKey("junior_developer"));
        Assert.Equal(3, expertOnlyMatrix.Roles.Count);
        Assert.Equal("custom/expert-all-roles:latest", expertOnlyMatrix.Roles["agentic_chat"].Model);
        Assert.Equal("custom/expert-all-roles:latest", expertOnlyMatrix.Roles["software_architect"].Model);
        Assert.Equal("custom/expert-all-roles:latest", expertOnlyMatrix.Roles["senior_developer"].Model);
    }

    [Fact]
    public void Generate_EqualQualityRank_ExpertAndMoeCompeteByDefaultRoleFamilyPreference()
    {
        var engine = new RecommendationEngine();
        var qwen36Moe = new CandidateModel(
            "jetelain/Qwen3.6-35B-A3B:custom",
            [UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
             UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
            "MoE", 35_000_000_000, 3_200_000_000, "UD-Q8_K_XL", 8, 41, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.MoE, AllowCpuOffload: true,
            Family: "Qwen3.6-35B-A3B", QualityRank: 3);
        var qwen38Expert = new CandidateModel(
            "jetelain/Qwen3.8-27B:custom",
            [UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
            "Dense", 27_800_000_000, null, "UD-Q4_K_XL", 4, 65, 4, 256, 262_144, 131_072,
            ModelClass: CandidateModelClass.Expert, AllowCpuOffload: false,
            Family: "Qwen3.8-27B", QualityRank: 3);

        var results = new[]
        {
            new BenchmarkTargetResult(Desktop, BenchmarkRunStatus.Succeeded, FixedStamp, FixedStamp,
            [
                Row("jetelain/Qwen3.6-35B-A3B:custom", 262_144, 30.0),
                Row("jetelain/Qwen3.8-27B:custom", 262_144, 30.0)
            ])
        };

        var matrix = engine.Generate(results, [qwen36Moe, qwen38Expert], generatedAt: FixedStamp);
        Assert.Equal("jetelain/Qwen3.8-27B:custom", matrix.Roles["agentic_chat"].Model);
        Assert.Equal("jetelain/Qwen3.8-27B:custom", matrix.Roles["software_architect"].Model);
        Assert.Equal("jetelain/Qwen3.8-27B:custom", matrix.Roles["senior_developer"].Model);
    }
}
