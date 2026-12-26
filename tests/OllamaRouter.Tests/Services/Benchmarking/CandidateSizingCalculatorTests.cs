using OllamaRouter.Options;
using OllamaRouter.Services.Benchmarking;
using OllamaRouter.Services.Hardware;

namespace OllamaRouter.Tests.Services.Benchmarking;

/// <summary>
/// Exact-value math pins for the pre-flight candidate sizing calculator (task #28, reworked
/// for the curated jetelain/* catalog + hybrid/UD sizing in task #166). MB = MiB (2^20)
/// throughout. The 8×5 hardware matrix (A7 of the task spec) is pinned as Theory rows; the
/// parametric-path boundary and fail-open semantics keep their original synthetic models.
/// </summary>
public class CandidateSizingCalculatorTests
{
    // ------------------------------------------------------------------
    //  Fixed-value math pins
    // ------------------------------------------------------------------

    [Fact]
    public void ComputeWeightsMB_27bDenseQ4_IsApproximately13900MB()
    {
        // 27.8e9 × 4 / 8 / 2^20 = 13 256.07 MB (MB = MiB, 2^20 — documented choice).
        var mb = CandidateSizingCalculator.ComputeWeightsMB(27_800_000_000, 4);
        Assert.Equal(13_256.073, mb, precision: 3);
    }

    [Fact]
    public void ComputeWeightsMB_4b5Q4_IsApproximately2146MB()
    {
        // 4.5e9 × 4 / 8 / 2^20 = 2145.767 MB (MB = MiB, 2^20).
        var mb = CandidateSizingCalculator.ComputeWeightsMB(4_500_000_000, 4);
        Assert.Equal(2145.767, mb, precision: 3);
    }

    [Fact]
    public void ComputeWeightsMB_35bQ8_IsApproximately33379MB()
    {
        // 35e9 × 8 / 8 / 2^20 = 33378.601 MB.
        var mb = CandidateSizingCalculator.ComputeWeightsMB(35_000_000_000, 8);
        Assert.Equal(33_378.601, mb, precision: 3);
    }

    [Fact]
    public void ComputeActiveWeightsMB_MoE_UsesActiveParams()
    {
        // 3.3e9 × 4 / 8 / 2^20 ≈ 1573.56 MB (~1.5 GiB decode buffer per the spec).
        var model = new CandidateModel(
            "moe-test", [UsageRole.JuniorDeveloper], "MoE",
            TotalParams: 35_000_000_000, ActiveParams: 3_300_000_000,
            "q4", 4, 64, 8, 128, 131_072, 131_072);

        var mb = CandidateSizingCalculator.ComputeActiveWeightsMB(model);
        Assert.Equal(1573.563, mb, precision: 3);

        // And it is NOT the full-weights size.
        Assert.NotEqual(CandidateSizingCalculator.ComputeWeightsMB(35_000_000_000, 4), mb);
    }

    [Fact]
    public void ComputeActiveWeightsMB_Dense_EqualstotalParams()
    {
        var model = new CandidateModel(
            "dense-test", [UsageRole.AgenticChat], "Dense",
            TotalParams: 27_800_000_000, ActiveParams: null,
            "q4", 4, 64, 8, 128, 131_072, 65_536);

        Assert.Equal(
            CandidateSizingCalculator.ComputeWeightsMB(27_800_000_000, 4),
            CandidateSizingCalculator.ComputeActiveWeightsMB(model));
    }

    [Fact]
    public void ComputeActiveWeightsMB_ActiveParamsSet_IsUsedRegardlessOfArchitectureString()
    {
        // Task #166 rule change: the gate is ActiveParams ?? TotalParams, NOT
        // Architecture == "MoE" — a synthetic "Dense" model with explicit active params
        // sizes its decode buffer from the active params.
        var model = new CandidateModel(
            "hybrid-test", [UsageRole.SeniorDeveloper], "Hybrid MoE",
            TotalParams: 124_600_000_000, ActiveParams: 10_000_000_000,
            "q4", 4, 49, 2, 128, 262_144, 131_072);

        // 10e9 × 4 / 8 / 2^20 = 4768.371582...
        Assert.Equal(4_768.3716, CandidateSizingCalculator.ComputeActiveWeightsMB(model), precision: 3);
    }

    [Fact]
    public void ComputeActiveWeightsMB_CuratedFlintQ4_Is1192MB()
    {
        // 2.5e9 × 4 / 8 / 2^20 = 1192.0928955... (parametric — NOT the 23 859 MiB resident
        // anchor, which only applies to the full-weights/decode-residency math).
        var flint = Default("jetelain/Flint:q4");
        Assert.Equal(1_192.093, CandidateSizingCalculator.ComputeActiveWeightsMB(flint), precision: 3);
    }

    [Fact]
    public void ComputeActiveWeightsMB_CuratedQwen4Q4_Is1431MB()
    {
        // 3.0e9 × 4 / 8 / 2^20 = 1430.51147...
        var qwen4Q4 = Default("jetelain/Qwen4-35B-A3B:q4");
        Assert.Equal(1_430.511, CandidateSizingCalculator.ComputeActiveWeightsMB(qwen4Q4), precision: 3);
    }

    [Fact]
    public void ComputeActiveWeightsMB_CuratedQwen4Q8_Is2861MB()
    {
        // 3.0e9 × 8 / 8 / 2^20 = 2861.022949...
        var qwen4Q8 = Default("jetelain/Qwen4-35B-A3B:q8");
        Assert.Equal(2_861.023, CandidateSizingCalculator.ComputeActiveWeightsMB(qwen4Q8), precision: 3);
    }

    [Fact]
    public void ComputeKvCacheMB_131k_Ctx_Is32768MB()
    {
        // 131072 × 64 layers × 8 kvHeads × 128 headDim × 2 (K+V) × 2 (f16) / 2^20 = 32768 MB.
        var mb = CandidateSizingCalculator.ComputeKvCacheMB(131_072, 64, 8, 128);
        Assert.Equal(32_768.0, mb, precision: 3);
    }

    [Fact]
    public void ComputeKvCacheMB_16k_Ctx_Is4096MB()
    {
        // 16384 × 64 × 8 × 128 × 2 × 2 / 2^20 = 4096 MB.
        var mb = CandidateSizingCalculator.ComputeKvCacheMB(16_384, 64, 8, 128);
        Assert.Equal(4_096.0, mb, precision: 3);
    }

    [Fact]
    public void ComputeKvCacheMB_262k_Ctx_Is65536MB()
    {
        var mb = CandidateSizingCalculator.ComputeKvCacheMB(262_144, 64, 8, 128);
        Assert.Equal(65_536.0, mb, precision: 3);
    }

    // ------------------------------------------------------------------
    //  Catalog shape: exactly the 8 curated jetelain/* entries
    // ------------------------------------------------------------------

    private static CandidateModel Default(string name) =>
        CandidateModelCatalogOptions.DefaultModels.First(m => m.Name == name);

    [Fact]
    public void DefaultModels_ContainsExactlyTheEightCuratedEntries_InDeclarationOrder()
    {
        var models = CandidateModelCatalogOptions.DefaultModels;
        Assert.Equal(
            [
                "jetelain/Flint:q4",
                "jetelain/Flint:q8",
                "jetelain/Qwen3.6-35B-A3B:q4",
                "jetelain/Qwen3.6-35B-A3B:code",
                "jetelain/Qwen3.8-27B:iq3",
                "jetelain/Qwen3.8-27B:latest",
                "jetelain/Qwen4-35B-A3B:q4",
                "jetelain/Qwen4-35B-A3B:q8",
                "jetelain/Inkling-2-Mini:q4",
                "jetelain/Inkling-2-Mini:q8",
                "jetelain/Muse-Glimmer-1.5:i3",
                "jetelain/Muse-Glimmer-1.5:q4"
            ],
            models.Select(m => m.Name).ToList());
        Assert.All(models, m => Assert.Equal(262_144, m.NativeContext));
    }

    [Fact]
    public void DefaultModels_Roles_MoECarriesAllFiveRoles_DenseCarriesExpertRolesOnly()
    {
        var moeRoles = new[]
        {
            UsageRole.JuniorDeveloper, UsageRole.BasicModel, UsageRole.AgenticChat,
            UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper
        };
        var basicFirstMoeRoles = new[]
        {
            UsageRole.BasicModel, UsageRole.JuniorDeveloper, UsageRole.AgenticChat,
            UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper
        };
        var expertRoles = new[]
        {
            UsageRole.AgenticChat, UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper
        };

        // Roles[0] is the PRIMARY role (the unfiltered benchmark row tag).
        Assert.Equal(moeRoles, Default("jetelain/Flint:q4").Roles);
        Assert.Equal(moeRoles, Default("jetelain/Flint:q8").Roles);
        Assert.Equal(basicFirstMoeRoles, Default("jetelain/Qwen3.6-35B-A3B:q4").Roles);
        Assert.Equal(basicFirstMoeRoles, Default("jetelain/Qwen3.6-35B-A3B:code").Roles);
        Assert.Equal(expertRoles, Default("jetelain/Qwen3.8-27B:iq3").Roles);
        Assert.Equal(expertRoles, Default("jetelain/Qwen3.8-27B:latest").Roles);
        Assert.Equal(basicFirstMoeRoles, Default("jetelain/Qwen4-35B-A3B:q4").Roles);
        Assert.Equal(basicFirstMoeRoles, Default("jetelain/Qwen4-35B-A3B:q8").Roles);
    }

    [Theory]
    [InlineData("jetelain/Flint:q4", "MoE", "UD-Q4_K_XL", 4, 39_800_000_000L, 2_500_000_000L, 49, 2, 128, 131_072,
        CandidateModelClass.MoE, true, 23_859.0, 2_048.0, "Flint", 11, null)]
    [InlineData("jetelain/Flint:q8", "MoE", "Q8_0", 8, 39_800_000_000L, 2_500_000_000L, 49, 2, 128, 131_072,
        CandidateModelClass.MoE, true, 40_346.0, 2_048.0, "Flint", 12, null)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "MoE", "UD-Q4_K_XL", 4, 35_000_000_000L, 3_200_000_000L, 41, 2, 128, 65_536,
        CandidateModelClass.MoE, true, 22_528.0, 22_528.0, "Qwen3.6-35B-A3B", 10, null)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "MoE", "UD-Q8_K_XL", 8, 35_000_000_000L, 3_200_000_000L, 41, 2, 128, 131_072,
        CandidateModelClass.MoE, true, 40_960.0, 22_528.0, "Qwen3.6-35B-A3B", 9, null)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "Dense", "UD-IQ3_S", 3, 27_800_000_000L, null, 65, 4, 256, 49_152,
        CandidateModelClass.Expert, false, 12_288.0, 65_536.0, "Qwen3.8-27B", 8, null)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "Dense", "UD-Q4_K_XL", 4, 27_800_000_000L, null, 65, 4, 256, 131_072,
        CandidateModelClass.Expert, false, 18_944.0, 65_536.0, "Qwen3.8-27B", 7, null)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "MoE", "UD-Q4_K_XL", 4, 56_400_000_000L, 3_000_000_000L, 41, 2, 256, 131_072,
        CandidateModelClass.MoE, true, 35_422.0, 12_288.0, "Qwen4-35B-A3B", 5, 10_987.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "MoE", "UD-Q8_K_XL", 8, 56_400_000_000L, 3_000_000_000L, 41, 2, 256, 131_072,
        CandidateModelClass.MoE, true, 60_266.0, 12_288.0, "Qwen4-35B-A3B", 6, 20_760.0)]
    [InlineData("jetelain/Inkling-2-Mini:q4", "MoE", "UD-Q4_K_XL", 4, 26_200_000_000L, 5_400_000_000L, 24, 2, 128, 131_072,
        CandidateModelClass.Expert, false, 18_022.0, 16_384.0, "Inkling-2-Mini", 4, null)]
    [InlineData("jetelain/Inkling-2-Mini:q8", "MoE", "UD-Q8_K_XL", 8, 26_200_000_000L, 5_400_000_000L, 24, 2, 128, 131_072,
        CandidateModelClass.Expert, false, 23_450.0, 16_384.0, "Inkling-2-Mini", 2, null)]
    [InlineData("jetelain/Muse-Glimmer-1.5:i3", "Dense", "UD-IQ3_XXS", 3, 29_600_000_000L, null, 52, 2, 128, 131_072,
        CandidateModelClass.Expert, false, 16_384.0, 13_312.0, "Muse-Glimmer-1.5", 3, null)]
    [InlineData("jetelain/Muse-Glimmer-1.5:q4", "Dense", "UD-Q4_K_XL", 4, 29_600_000_000L, null, 52, 2, 128, 131_072,
        CandidateModelClass.Expert, false, 18_432.0, 13_312.0, "Muse-Glimmer-1.5", 1, null)]
    public void DefaultModels_EntryValues_MatchTheCuratedSpec(
        string name, string architecture, string quantization, int bitsPerWeight, long totalParams,
        long? activeParams, int layers, int kvHeads, int headDim, int defaultContext,
        CandidateModelClass modelClass, bool allowCpuOffload, double estimatedWeightsMB,
        double kvBytesPerToken, string family, int qualityRank, double? expectedMmapOffloadableWeightsMB)
    {
        var model = Default(name);
        Assert.Equal(architecture, model.Architecture);
        Assert.Equal(quantization, model.Quantization);
        Assert.Equal(bitsPerWeight, model.BitsPerWeight);
        Assert.Equal(totalParams, model.TotalParams);
        Assert.Equal(activeParams, model.ActiveParams);
        Assert.Equal(layers, model.Layers);
        Assert.Equal(kvHeads, model.KvHeads);
        Assert.Equal(headDim, model.HeadDim);
        Assert.Equal(defaultContext, model.DefaultContext);
        Assert.Equal(modelClass, model.ModelClass);
        Assert.Equal(allowCpuOffload, model.AllowCpuOffload);
        Assert.Equal(estimatedWeightsMB, model.EstimatedWeightsMB);
        Assert.Equal(kvBytesPerToken, model.KvBytesPerToken);
        Assert.Equal(family, model.Family);
        Assert.Equal(qualityRank, model.QualityRank);
        // Task #182: exactly the two Qwen4 entries carry SSD-offloadable Engram weights;
        // every other curated entry (and all synthetic models) stays null.
        Assert.Equal(expectedMmapOffloadableWeightsMB, model.MmapOffloadableWeightsMB);
    }

    // ------------------------------------------------------------------
    //  Effective weights + effective KV helper pins (A7)
    // ------------------------------------------------------------------

    [Fact]
    public void ComputeEffectiveWeightsMB_CuratedModels_UseEstimatedWeightsMB()
    {
        // The UD mixed-precision resident footprints replace the parametric formula.
        Assert.Equal(23_859.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Flint:q4")));
        Assert.Equal(40_346.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Flint:q8")));
        Assert.Equal(22_528.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen3.6-35B-A3B:q4")));
        Assert.Equal(40_960.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen3.6-35B-A3B:code")));
        Assert.Equal(12_288.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen3.8-27B:iq3")));
        Assert.Equal(18_944.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen3.8-27B:latest")));
        Assert.Equal(35_422.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen4-35B-A3B:q4")));
        Assert.Equal(60_266.0, CandidateSizingCalculator.ComputeEffectiveWeightsMB(Default("jetelain/Qwen4-35B-A3B:q8")));
    }

    [Fact]
    public void ComputeEffectiveWeightsMB_SyntheticModelWithoutAnchor_FallsBackToParametric()
    {
        var synthetic = new CandidateModel(
            "synthetic", [UsageRole.AgenticChat], "Dense",
            TotalParams: 27_800_000_000, ActiveParams: null,
            "q4", 4, 65, 4, 256, 262_144, 131_072);

        Assert.Equal(
            CandidateSizingCalculator.ComputeWeightsMB(27_800_000_000, 4),
            CandidateSizingCalculator.ComputeEffectiveWeightsMB(synthetic));
    }

    [Theory]
    // A7 KV pins: calibrated bytes/token × ctx / 2^20 (exact on these rungs).
    [InlineData("jetelain/Flint:q4", 16_384, 32.0)]
    [InlineData("jetelain/Flint:q4", 32_768, 64.0)]
    [InlineData("jetelain/Flint:q4", 49_152, 96.0)]
    [InlineData("jetelain/Flint:q4", 131_072, 256.0)]
    [InlineData("jetelain/Flint:q4", 262_144, 512.0)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", 16_384, 352.0)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", 32_768, 704.0)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", 49_152, 1_056.0)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", 131_072, 2_816.0)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", 262_144, 5_632.0)]
    [InlineData("jetelain/Qwen3.8-27B:latest", 16_384, 1_024.0)]
    [InlineData("jetelain/Qwen3.8-27B:latest", 32_768, 2_048.0)]
    [InlineData("jetelain/Qwen3.8-27B:latest", 49_152, 3_072.0)]
    [InlineData("jetelain/Qwen3.8-27B:latest", 131_072, 8_192.0)]
    [InlineData("jetelain/Qwen3.8-27B:latest", 262_144, 16_384.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", 16_384, 192.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", 32_768, 384.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", 49_152, 576.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", 131_072, 1_536.0)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", 262_144, 3_072.0)]
    public void ComputeEffectiveKvCacheMB_CalibratedBytesPerToken_PinsA7Values(string name, int ctx, double expectedMB)
    {
        Assert.Equal(
            expectedMB,
            CandidateSizingCalculator.ComputeEffectiveKvCacheMB(Default(name), ctx),
            precision: 6);
    }

    [Fact]
    public void ComputeEffectiveKvCacheMB_SyntheticModelWithoutCalibration_FallsBackToParametric()
    {
        var synthetic = new CandidateModel(
            "synthetic", [UsageRole.AgenticChat], "Dense",
            TotalParams: 27_800_000_000, ActiveParams: null,
            "q4", 4, 65, 4, 256, 262_144, 131_072);

        Assert.Equal(
            CandidateSizingCalculator.ComputeKvCacheMB(262_144, 65, 4, 256),
            CandidateSizingCalculator.ComputeEffectiveKvCacheMB(synthetic, 262_144));
    }

    // ------------------------------------------------------------------
    //  Hardware test profiles (A6)
    // ------------------------------------------------------------------

    private static NodeHardwareProfile Profile(long fastMB, long systemRamMB = 32_768, bool unified = false) =>
        new("node", "linux", "x64", unified, systemRamMB,
            unified ? SystemRamType.AppleUnified : SystemRamType.Ddr5,
            [], fastMB, 0);

    /// <summary>P8: 8 GB discrete GPU + 64 GB DDR5 RAM.</summary>
    private static NodeHardwareProfile P8() => Profile(8_192, systemRamMB: 65_536);

    /// <summary>P16: 16 GB discrete GPU + 64 GB DDR5 RAM.</summary>
    private static NodeHardwareProfile P16() => Profile(16_384, systemRamMB: 65_536);

    /// <summary>U64: 64 GB unified memory.</summary>
    private static NodeHardwareProfile U64() => Profile(65_536, systemRamMB: 65_536, unified: true);

    /// <summary>U96: 96 GB unified memory.</summary>
    private static NodeHardwareProfile U96() => Profile(98_304, systemRamMB: 98_304, unified: true);

    /// <summary>TTM88: 88 GB TTM VRAM pool (90 112 MiB) on a 96 GB server.</summary>
    private static NodeHardwareProfile Ttm88() => Profile(90_112, systemRamMB: 98_304);

    // Task #182 AC profiles (NEW helpers — distinct from the U64/U96 matrix profiles):

    /// <summary>Aiserver2: 60 416 MiB unified memory (the 64 GB-class AC node).</summary>
    private static NodeHardwareProfile Aiserver2() => Profile(60_416, systemRamMB: 65_536, unified: true);

    /// <summary>U96Ai: 93 184 MiB unified memory (the 96 GB-class AC node).</summary>
    private static NodeHardwareProfile U96Ai() => Profile(93_184, systemRamMB: 98_304, unified: true);

    /// <summary>U32: 32 768 MiB unified memory.</summary>
    private static NodeHardwareProfile U32() => Profile(32_768, systemRamMB: 32_768, unified: true);

    /// <summary>Laptop8x32: 8 GB discrete GPU + 32 GB RAM (non-unified laptop).</summary>
    private static NodeHardwareProfile Laptop8x32() => Profile(8_192, systemRamMB: 32_768);

    private static NodeHardwareProfile ProfileById(string id) => id switch
    {
        "P8" => P8(),
        "P16" => P16(),
        "U64" => U64(),
        "U96" => U96(),
        "TTM88" => Ttm88(),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    // ------------------------------------------------------------------
    //  The A7 8-model × 5-profile verdict matrix
    // ------------------------------------------------------------------
    // Limits: P8 7 536.64 / P16 15 073.28 / U64 60 293.12 / U96 90 439.68 / TTM88 82 903.04 MiB.
    // Rungs: P8 @16k/131k/256k, P16 @32k/48k/128k(131 072), U64/U96/TTM88 @256k.
    // Task #182: the trailing expectedRequiresMmap column is true ONLY on the two q8/U64
    // rungs (32k + 256k) — standard residency 60 650 / 63 338 exceeds the 60 293.12 limit,
    // the lazy-mmap fallback (41 938.0 / 44 626.0) rescues them. All 77 other rows keep
    // their pre-#182 verdict (Flint/Qwen3.6 carry no mmap metadata; q4 standard-fits).

    [Theory]
    [InlineData("jetelain/Flint:q4", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P8", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q4", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P8", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Flint:q8", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P8", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:q4", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P8", 262_144, MemoryFitStatus.PrunedKvCache, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.6-35B-A3B:code", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P8", 16_384, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P8", 131_072, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P8", 262_144, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P16", 49_152, MemoryFitStatus.PrunedKvCache, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "P16", 131_072, MemoryFitStatus.PrunedKvCache, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:iq3", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P8", 16_384, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P8", 131_072, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P8", 262_144, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P16", 32_768, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P16", 49_152, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "P16", 131_072, MemoryFitStatus.PrunedWeights, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen3.8-27B:latest", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P8", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "U64", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q4", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P8", 16_384, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P8", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P8", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P16", 32_768, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P16", 49_152, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P16", 131_072, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "P16", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "U64", 32_768, MemoryFitStatus.Fits, true)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "U64", 262_144, MemoryFitStatus.Fits, true)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "U96", 262_144, MemoryFitStatus.Fits, false)]
    [InlineData("jetelain/Qwen4-35B-A3B:q8", "TTM88", 262_144, MemoryFitStatus.Fits, false)]
    public void Evaluate_CuratedMatrix_MatchesTheVerifiedA7Verdicts(
        string modelName, string profileId, int ctx, MemoryFitStatus expected, bool expectedRequiresMmap)
    {
        var estimate = CandidateSizingCalculator.Evaluate(Default(modelName), ctx, ProfileById(profileId));
        Assert.Equal(expected, estimate.Status);
        Assert.Equal(expectedRequiresMmap, estimate.RequiresMmap);
        if (expected is MemoryFitStatus.Fits && !expectedRequiresMmap)
        {
            Assert.Null(estimate.Reason);
        }
        else
        {
            // Prunes AND Fits-with-mmap carry a non-null reason (the mmap verdict explanation).
            Assert.NotNull(estimate.Reason);
        }
    }

    // ------------------------------------------------------------------
    //  A7 exact-value pins: decode-bound fits/prunes + the ≥88 GB VRAM guarantee
    // ------------------------------------------------------------------

    [Fact]
    public void Qwen36Q4_P8_256k_DecodeFitsTight_With378MiBHeadroom()
    {
        // decode = active 3.2e9×4/8/2^20 = 1 525.879 + KV 5 632.0 = 7 157.879 ≤ 7 536.64
        // (378.76 MiB headroom — keep, do NOT "fix"); residency 22 528 + 5 632 = 28 160.0 ≤
        // 0.92 × (8 192 + 65 536) = 67 829.76 → Fits.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen3.6-35B-A3B:q4"), 262_144, P8());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Equal(22_528.0, estimate.WeightsMB, precision: 3);
        Assert.Equal(1_525.879, estimate.ActiveWeightsMB, precision: 3);
        Assert.Equal(5_632.0, estimate.KvCacheMB, precision: 3);
        Assert.Equal(28_160.0, estimate.TotalRequiredMB, precision: 3);
        Assert.Equal(8_192, estimate.FastMemoryMB);
    }

    [Fact]
    public void Qwen36Code_P8_256k_DecodeBoundPrunedKvCache_WhileResidencyFits()
    {
        // decode = 3 051.758 + 5 632.0 = 8 683.758 > 7 536.64 → PrunedKvCache (the active
        // buffer alone, 3 051.758, is below the limit — decode-bound, NOT weights).
        // Residency still fits (40 960 + 5 632 = 46 592.0 ≤ 67 829.76) — the "fits memory,
        // evaluated empirically at runtime" case: the model is pulled, the 256k rung prunes.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen3.6-35B-A3B:code"), 262_144, P8());
        Assert.Equal(MemoryFitStatus.PrunedKvCache, estimate.Status);
        Assert.Contains("active MoE weights + KV cache", estimate.Reason);
        Assert.Equal(40_960.0, estimate.WeightsMB, precision: 3);
        Assert.Equal(3_051.758, estimate.ActiveWeightsMB, precision: 3);
        Assert.Equal(46_592.0, estimate.TotalRequiredMB, precision: 3);
    }

    [Fact]
    public void Qwen36Code_P8_131k_Fits_LargestSurvivingRung()
    {
        // decode = 3 051.758 + 2 816.0 = 5 867.758 ≤ 7 536.64 → Fits (largest surviving rung).
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen3.6-35B-A3B:code"), 131_072, P8());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
    }

    [Fact]
    public void Qwen38Iq3_P16_48k_PrunedKvCache_ConservativeDenseRule()
    {
        // 12 288 + 3 072 = 15 360.0 > 15 073.28 (92% of 16 384) → PrunedKvCache. Deliberately
        // conservative (2026-11-22 product decision): empirical reports put the real boundary
        // at ~48–64k on a dedicated 16 GiB node; the 92% rule prunes one rung early.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen3.8-27B:iq3"), 49_152, P16());
        Assert.Equal(MemoryFitStatus.PrunedKvCache, estimate.Status);
        Assert.Contains("KV", estimate.Reason);
    }

    [Fact]
    public void Qwen38Latest_U64_256k_Fits()
    {
        // 18 944 + 16 384 = 35 328.0 ≤ 60 293.12 → Fits.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen3.8-27B:latest"), 262_144, U64());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Equal(35_328.0, estimate.TotalRequiredMB, precision: 3);
    }

    [Fact]
    public void Qwen4Q8_U64_256k_FitsWithMmap_ReserveClampedTo2048()
    {
        // Task #182: on 64 GB unified memory (limit 60 293.12 MiB), decode (2 861.02 + 3 072 =
        // 5 933.02 MiB) fits, but standard residency (60 266 + 3 072 = 63 338 MiB) exceeds the
        // limit → the lazy-mmap fallback rescues the rung: (60 266 − 20 760) + min(2 048,
        // 20 760) + 3 072 = 44 626.0 ≤ 60 293.12 → Fits with use_mmap=true (the working-set
        // reserve is clamped DOWN to the fixed 2 048 MiB; the 20 760 MiB Engram stays on SSD).
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, U64());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.True(estimate.RequiresMmap);
        Assert.Equal(44_626.0, estimate.MmapTotalRequiredMB!.Value, precision: 3);
        Assert.Equal(63_338.0, estimate.TotalRequiredMB, precision: 3);
        Assert.NotNull(estimate.Reason);
        Assert.Contains("use_mmap=true", estimate.Reason);
    }

    [Fact]
    public void Qwen4Q8_U96_256k_Fits_63338Within90439()
    {
        // 60 266 + 3 072 = 63 338.0 ≤ 90 439.68 (92% of 98 304) → Fits (100% VRAM run).
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, U96());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Equal(63_338.0, estimate.TotalRequiredMB, precision: 3);
    }

    [Fact]
    public void Qwen4Q4_U64_256k_Fits_38494Within60293()
    {
        // 35 422 + 3 072 = 38 494.0 ≤ 60 293.12 (92% of 65 536) → Fits.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q4"), 262_144, U64());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Equal(38_494.0, estimate.TotalRequiredMB, precision: 3);
    }

    [Fact]
    public void NonOffloadableHybridMoe_P8_PrunedWeights_UsesDenseWording_NeverTheMoEOffloadWording()
    {
        // AllowCpuOffload = false → strict dense path even when Architecture says Hybrid MoE:
        // the reason is the dense wording ("weights … alone exceed"), NOT "full MoE weights...".
        var nonOffloadHybridMoe = new CandidateModel(
            "synthetic/hybrid-strict:latest", [UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
            "Hybrid MoE", 124_600_000_000L, 10_000_000_000L, "UD-Q4_K_XL", 4, 49, 2, 128, 262_144, 131_072,
            ModelClass: CandidateModelClass.Expert, AllowCpuOffload: false, EstimatedWeightsMB: 71_583.0, KvBytesPerToken: 26_624.0);
        var estimate = CandidateSizingCalculator.Evaluate(nonOffloadHybridMoe, 16_384, P8());
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("weights", estimate.Reason);
        Assert.Contains("alone exceed", estimate.Reason);
        Assert.DoesNotContain("full MoE weights", estimate.Reason);
    }

    // ------------------------------------------------------------------
    //  Task #182: SSD Engram mmap two-pass residency (use_mmap fallback)
    // ------------------------------------------------------------------
    // AC profile limits: Aiserver2 55 582.72 / U96Ai 85 729.28 / U32 30 146.56 MiB;
    // Laptop8x32 decode limit 7 536.64, residency 40 960 → limit 37 683.2 MiB. Curated mmap
    // math (verified): q8@256k standard 63 338 / mmap 44 626.0; q4@256k standard 38 494 /
    // mmap 29 555.0; active q8 2 861.023, q4 1 430.511; KV@256k 3 072 (12 288 B/tok).

    [Fact]
    public void Qwen4Q8_Aiserver2_256k_FitsWithMmap_44626()
    {
        // 60 416 MiB unified → limit 55 582.72 MiB. Decode (2 861.023 + 3 072 = 5 933.023)
        // fits; standard residency 63 338 exceeds the limit; mmap: (60 266 − 20 760) + 2 048
        // + 3 072 = 44 626.0 ≤ 55 582.72 → Fits with use_mmap=true.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, Aiserver2());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.True(estimate.RequiresMmap);
        Assert.Equal(44_626.0, estimate.MmapTotalRequiredMB!.Value, precision: 3);
        Assert.Equal(63_338.0, estimate.TotalRequiredMB, precision: 3);
        Assert.Contains("use_mmap=true", estimate.Reason);
    }

    [Fact]
    public void Qwen4Q4_Aiserver2_256k_Fits_StandardResidency_NoMmap()
    {
        // Standard residency 35 422 + 3 072 = 38 494.0 ≤ 55 582.72 → plain Fits: use_mmap is
        // NEVER selected when standard residency already fits (preserves --load-mode none/dio
        // performance on well-provisioned nodes).
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q4"), 262_144, Aiserver2());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.False(estimate.RequiresMmap);
        Assert.Null(estimate.MmapTotalRequiredMB);
        Assert.Null(estimate.Reason);
    }

    [Fact]
    public void Qwen4Q8_U96Ai_256k_Fits_StandardResidency_NoMmap()
    {
        // 93 184 MiB unified → limit 85 729.28 ≥ 63 338 → standard Fits, mmap NOT enabled
        // even though the entry carries mmap metadata.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, U96Ai());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.False(estimate.RequiresMmap);
        Assert.Null(estimate.MmapTotalRequiredMB);
        Assert.Null(estimate.Reason);
    }

    [Fact]
    public void Qwen4Q4_U32_256k_FitsWithMmap_29555()
    {
        // 32 768 MiB unified → limit 30 146.56. Decode (1 430.511 + 3 072 = 4 502.511) fits;
        // standard 38 494 > limit; mmap: (35 422 − 10 987) + 2 048 + 3 072 = 29 555.0 ≤
        // 30 146.56 → Fits with use_mmap=true.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q4"), 262_144, U32());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.True(estimate.RequiresMmap);
        Assert.Equal(29_555.0, estimate.MmapTotalRequiredMB!.Value, precision: 3);
        Assert.Contains("use_mmap=true", estimate.Reason);
    }

    [Fact]
    public void Qwen4Q4_Laptop8x32_256k_FitsWithMmap_29555_NonUnifiedResidency()
    {
        // Decode limit 0.92 × 8 192 = 7 536.64 (4 502.511 fits); residency 8 192 + 32 768 =
        // 40 960 → limit 37 683.2: standard 38 494 > limit; mmap 29 555.0 ≤ 37 683.2 → Fits.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q4"), 262_144, Laptop8x32());
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.True(estimate.RequiresMmap);
        Assert.Equal(29_555.0, estimate.MmapTotalRequiredMB!.Value, precision: 3);
        Assert.Contains("use_mmap=true", estimate.Reason);
    }

    [Fact]
    public void Qwen4Q8_TinyUnifiedNodes_DecodeOverflow_PrunesBeforeAnyMmapConsideration()
    {
        // The active-decode fast-memory pass runs FIRST and mmap metadata can shrink neither
        // the active weights nor the KV cache.

        // 4 096 MiB unified → limit 3 768.32: decode 5 933.023 > limit, active alone
        // 2 861.023 ≤ limit → PrunedKvCache, existing wording, NO mmap diagnostic.
        var kvPruned = CandidateSizingCalculator.Evaluate(
            Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, Profile(4_096, unified: true));
        Assert.Equal(MemoryFitStatus.PrunedKvCache, kvPruned.Status);
        Assert.Contains("active MoE weights + KV cache", kvPruned.Reason);
        Assert.False(kvPruned.RequiresMmap);
        Assert.Null(kvPruned.MmapTotalRequiredMB);

        // 2 048 MiB unified → limit 1 884.16: the active buffer ALONE exceeds it →
        // PrunedWeights (weights attribution), still no mmap diagnostic.
        var weightsPruned = CandidateSizingCalculator.Evaluate(
            Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, Profile(2_048, unified: true));
        Assert.Equal(MemoryFitStatus.PrunedWeights, weightsPruned.Status);
        Assert.Contains("active MoE weights + KV cache", weightsPruned.Reason);
        Assert.False(weightsPruned.RequiresMmap);
        Assert.Null(weightsPruned.MmapTotalRequiredMB);
    }

    [Fact]
    public void Qwen4Q8_30720Unified_256k_MmapAlsoFails_PrunedWeights_WithMmapDiagnostic()
    {
        // 30 720 MiB unified → limit 28 262.4: decode 5 933.023 fits; standard 63 338 exceeds;
        // mmap 44 626.0 ALSO exceeds → PrunedWeights with the BYTE-IDENTICAL base wording;
        // the mmap total rides on the estimate as a diagnostic only (RequiresMmap stays false).
        var estimate = CandidateSizingCalculator.Evaluate(
            Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, Profile(30_720, unified: true));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("full MoE weights", estimate.Reason);
        Assert.False(estimate.RequiresMmap);
        Assert.Equal(44_626.0, estimate.MmapTotalRequiredMB!.Value, precision: 3);
    }

    [Fact]
    public void MmapReserveClamp_OffloadableBelowReserve_MmapTotalEqualsTotalRequired_NeverRescues()
    {
        // Reserve-clamp identity (fixed formula): when offloadableMB ≤ 2 048 the reserve
        // equals the offloadable size, so mmapTotal = (weights − offloadable) + offloadable
        // + KV = totalRequired — the mmap pass can NEVER rescue a rung the standard pass
        // failed (it fails exactly when standard fails).
        var clamped = new CandidateModel(
            "synthetic/mmap-clamp:q8", [UsageRole.AgenticChat], "MoE",
            TotalParams: 40_000_000_000, ActiveParams: 4_000_000_000,
            "q8", 8, Layers: 64, KvHeads: 8, HeadDim: 128,
            NativeContext: 131_072, DefaultContext: 131_072,
            ModelClass: CandidateModelClass.MoE,
            AllowCpuOffload: true,
            EstimatedWeightsMB: 38_147.0,
            MmapOffloadableWeightsMB: 500.0);

        // fast = 16 384 (0 system RAM): decode 3 814.7 + 4 096 = 7 910.7 ≤ 15 073.28 fits;
        // standard 38 147 + 4 096 = 42 243 > 15 073.28; mmap total == 42 243.0 (identity)
        // > limit → PrunedWeights WITH the diagnostic populated.
        var estimate = CandidateSizingCalculator.Evaluate(clamped, 16_384, Profile(16_384, systemRamMB: 0));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("full MoE weights", estimate.Reason);
        Assert.False(estimate.RequiresMmap);
        Assert.NotNull(estimate.MmapTotalRequiredMB);
        Assert.Equal(estimate.TotalRequiredMB, estimate.MmapTotalRequiredMB.Value, precision: 6);
    }

    [Fact]
    public void Qwen4Q8_UnknownProfile_Assumed_NewMmapFieldsDefault()
    {
        // Fail-open shape is unchanged: both new fields default on the Assumed path.
        var estimate = CandidateSizingCalculator.Evaluate(Default("jetelain/Qwen4-35B-A3B:q8"), 262_144, profile: null);
        Assert.Equal(MemoryFitStatus.Assumed, estimate.Status);
        Assert.False(estimate.RequiresMmap);
        Assert.Null(estimate.MmapTotalRequiredMB);
    }

    [Fact]
    public void DenseWithMmapMetadata_StillStrictDensePath_NoMmapFallback()
    {
        // Dense-path invariant: the mmap fallback applies to the CPU-offload (MoE) path ONLY.
        // A dense model carrying mmap metadata on a tight profile keeps the dense prune
        // wording and never reports mmap fields. (No curated dense-engram model exists — a
        // future dense-engram hybrid would apply the fallback against TotalFastMemoryMB only
        // when the engram is CPU/SSD-resident; NOT implemented — see the type-level docs.)
        var denseWithMmap = new CandidateModel(
            "synthetic/dense-engram:q4", [UsageRole.SoftwareArchitect, UsageRole.SeniorDeveloper],
            "Dense", 27_800_000_000L, null, "q4", 4, 65, 4, 256, 262_144, 131_072,
            ModelClass: CandidateModelClass.Expert, AllowCpuOffload: false,
            EstimatedWeightsMB: 35_422.0, MmapOffloadableWeightsMB: 10_987.0);
        var estimate = CandidateSizingCalculator.Evaluate(denseWithMmap, 16_384, P8());
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("alone exceed", estimate.Reason);
        Assert.DoesNotContain("full MoE weights", estimate.Reason);
        Assert.False(estimate.RequiresMmap);
        Assert.Null(estimate.MmapTotalRequiredMB);
    }

    // ------------------------------------------------------------------
    //  Dense pruning (synthetic + curated)
    // ------------------------------------------------------------------

    private static readonly CandidateModel Qwen27b =
        Default("jetelain/Qwen3.8-27B:latest");

    [Fact]
    public void Dense_27bPrunedOn8GBProfile_WeightsDoNotFit()
    {
        // 8 GB fast, 8192 × 0.92 = 7536.64 limit; the 18 944 MiB resident anchor alone exceeds it.
        var estimate = CandidateSizingCalculator.Evaluate(Qwen27b, 16_384, Profile(8192));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.NotNull(estimate.Reason);
        Assert.Contains("weights", estimate.Reason);
    }

    [Fact]
    public void Dense_27bFitsOn32GBProfile_16kCtx()
    {
        // 32768 × 0.92 = 30146.6 limit; 18 944 + 1 024 = 19 968 ≤ limit → Fits.
        var estimate = CandidateSizingCalculator.Evaluate(Qwen27b, 16_384, Profile(32_768));
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Null(estimate.Reason);
        Assert.Equal(32_768, estimate.FastMemoryMB);
    }

    [Fact]
    public void Dense_27bPrunedKvCache_WhenOnlySumExceeds()
    {
        // Fast memory sized so weights fit but weights + 131k KV does not:
        // limit must be in (18 944, 27 136). Use fast = 22 000 → limit = 20 240: weights
        // 18 944 ≤ 20 240, sum 18 944 + 8 192 = 27 136 > 20 240.
        var estimate = CandidateSizingCalculator.Evaluate(Qwen27b, 131_072, Profile(22_000));
        Assert.Equal(MemoryFitStatus.PrunedKvCache, estimate.Status);
        Assert.Contains("KV", estimate.Reason);
    }

    [Fact]
    public void Dense_ExactlyAt92PercentLimit_Fits()
    {
        // Boundary semantics: prune only when STRICTLY greater than the limit.
        // Build a tiny synthetic model so the required total lands exactly on the limit.
        // weights = 90 MB exactly: p × 4 / 8 / 2^20 = 90 → p = 90 × 2 × 2^20 = 188743680.
        // KV = 2 MB: ctx = 524288, layers = 1, kvHeads = 1, headDim = 1, bpe = 2 →
        // 524288 × 1 × 1 × 1 × 2 × 2 / 2^20 = 2 MB. total = 92.0 exactly.
        // fast = 10000 → limit = 0.92 × 10000 = 92.0 → NOT strictly greater → Fits.
        var exact = new CandidateModel(
            "exact-fit", [UsageRole.BasicModel], "Dense",
            TotalParams: 188_743_680, ActiveParams: null,
            "q4", 4, Layers: 1, KvHeads: 1, HeadDim: 1,
            NativeContext: 131_072, DefaultContext: 131_072);
        var weights = CandidateSizingCalculator.ComputeWeightsMB(exact.TotalParams, 4);
        var kv = CandidateSizingCalculator.ComputeKvCacheMB(524_288, 1, 1, 1);
        Assert.Equal(90.0, weights, precision: 3);
        Assert.Equal(2.0, kv, precision: 3);

        var estimate = CandidateSizingCalculator.Evaluate(exact, 524_288, Profile(10_000));
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
    }

    [Fact]
    public void Dense_JustAbove92PercentLimit_IsPruned()
    {
        // Same model, slightly smaller fast memory: limit drops below the 92 MB total.
        var exact = new CandidateModel(
            "exact-fit", [UsageRole.BasicModel], "Dense",
            TotalParams: 188_743_680, ActiveParams: null,
            "q4", 4, Layers: 1, KvHeads: 1, HeadDim: 1,
            NativeContext: 131_072, DefaultContext: 131_072);
        // fast = 99 → limit = 0.92 × 99 = 91.08 < 92 → PrunedKvCache
        // (weights 90 ≤ 91.08, but the sum 92 is strictly above the limit).
        var estimate = CandidateSizingCalculator.Evaluate(exact, 524_288, Profile(99));
        Assert.Equal(MemoryFitStatus.PrunedKvCache, estimate.Status);
    }

    // ------------------------------------------------------------------
    //  MoE rules (CPU-offload path, AllowCpuOffload = true)
    // ------------------------------------------------------------------

    private static readonly CandidateModel Qwen35bA3b =
        Default("jetelain/Qwen3.6-35B-A3B:q4");

    /// <summary>
    /// A fresh synthetic offloadable MoE with the ORIGINAL 64/8/128 geometry, so the
    /// 38 147.0 / 3 814.7 / 4 096 / 32 768 parametric pins stay exact (a <c>with</c>-override
    /// of the curated 41/2/128 geometry would drift the KV values).
    /// </summary>
    private static CandidateModel BigQ8Moe() => new(
        "moe:40b-q8", [UsageRole.AgenticChat], "MoE",
        TotalParams: 40_000_000_000, ActiveParams: 4_000_000_000,
        "q8", 8, Layers: 64, KvHeads: 8, HeadDim: 128,
        NativeContext: 131_072, DefaultContext: 131_072,
        ModelClass: CandidateModelClass.MoE,
        AllowCpuOffload: true);

    [Fact]
    public void Moe_ActiveBufferFits24GB_Fits()
    {
        // Active 3.2B q4 = 1 525.879 MB + KV(65k) 1 408.0 MB = 2 933.879 ≤ 0.92 × 24576 =
        // 22609.9 → decode fits. Full 22 528 + 1 408 = 23 936.0 ≤ 0.92 × (24576 + 65536 sys)
        // = 82 903.04 → residency fits.
        var estimate = CandidateSizingCalculator.Evaluate(Qwen35bA3b, 65_536, Profile(24_576, systemRamMB: 65_536));
        Assert.Equal(MemoryFitStatus.Fits, estimate.Status);
        Assert.Equal(1_525.879, estimate.ActiveWeightsMB, precision: 3);
        Assert.Equal(22_528.0, estimate.WeightsMB, precision: 3);
    }

    [Fact]
    public void Moe_FullWeightsDoNotFitFastPlusSystem_NonUnified_Pruned()
    {
        // Decode (active buffer + KV) fits in fast memory, but the FULL weights + KV cannot
        // be resident in any tier: 40B q8 MoE with 4B active params:
        // weights = 40e9 × 8 / 8 / 2^20 = 38147.0, active = 3814.7, KV(16k) = 4096.
        // fast = 16384 → limit 15069.1: decode 3814.7 + 4096 = 7910.7 ≤ limit → decode fits.
        // Full: 38147.0 + 4096 = 42243.0 > 0.92 × (16384 + 0 system) = 15069.1 →
        // PrunedWeights ("full MoE weights do not fit").
        var big = BigQ8Moe();
        var estimate = CandidateSizingCalculator.Evaluate(big, 16_384, Profile(16_384, systemRamMB: 0));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("full MoE weights", estimate.Reason);
    }

    [Fact]
    public void Moe_Unified_FullWeightsMustFitFast_Pruned()
    {
        // Unified: the fast tier is the only tier. Same 40B q8 MoE model on a 40 GB unified
        // node: decode 7910.7 ≤ 0.92 × 40960 = 37683.2 → fits; full 42243.0 > 37683.2 →
        // PrunedWeights.
        var big = BigQ8Moe();
        var estimate = CandidateSizingCalculator.Evaluate(big, 16_384, Profile(40_960, unified: true));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
        Assert.Contains("full MoE weights", estimate.Reason);
    }

    [Fact]
    public void Moe_DecodeBufferExceedsFastMemory_PrunedKvCache()
    {
        // 40B q8 MoE: active 3814.7 + KV(131k) 32768 = 36582.7; fast 30720 → limit 28262.4 →
        // active alone (3814.7) ≤ limit, but the decode sum exceeds → PrunedKvCache.
        var big = BigQ8Moe();
        var estimate = CandidateSizingCalculator.Evaluate(big, 131_072, Profile(30_720, systemRamMB: 65_536));
        Assert.Equal(MemoryFitStatus.PrunedKvCache, estimate.Status);
    }

    [Fact]
    public void Moe_ActiveBufferAloneExceedsLimit_PrunedWeights_Attribution()
    {
        // Active buffer ALONE exceeds the fast limit → the prune is attributed to the
        // weights (PrunedWeights), not the KV cache.
        var big = BigQ8Moe(); // active = 3814.7 MB
        // fast = 3000 → limit = 2760.0 < 3814.7 (active alone).
        var estimate = CandidateSizingCalculator.Evaluate(big, 16_384, Profile(3_000, systemRamMB: 65_536));
        Assert.Equal(MemoryFitStatus.PrunedWeights, estimate.Status);
    }

    // ------------------------------------------------------------------
    //  Fail-open (unknown profile)
    // ------------------------------------------------------------------

    [Fact]
    public void UnknownProfile_IsAssumed_WithNoPruning()
    {
        var estimate = CandidateSizingCalculator.Evaluate(Qwen27b, 262_144, profile: null);
        Assert.Equal(MemoryFitStatus.Assumed, estimate.Status);
        Assert.Null(estimate.Reason);
        Assert.Null(estimate.FastMemoryMB);
        // All sizes are still computed (effective values):
        // weights = the 18 944 MiB resident anchor (NOT the parametric 13 256.073);
        // KV = the calibrated 65 KB/tok × 262 144 / 2^20 = 16 384.0 (NOT the parametric 65 536).
        Assert.Equal(18_944.0, estimate.WeightsMB, precision: 3);
        Assert.Equal(16_384.0, estimate.KvCacheMB, precision: 3);
        // Active weights stay PURELY PARAMETRIC per the A4 rule (ActiveParams ?? Total ×
        // bits / 8 / 2^20): 27.8e9 × 4 / 8 / 2^20 = 13 256.073 — the 18 944 MiB anchor
        // (UD layout + mmproj) never applies to the decode buffer.
        Assert.Equal(13_256.073, estimate.ActiveWeightsMB, precision: 3);
    }

    [Fact]
    public void ZeroFastMemoryProfile_IsAssumed_WithNoPruning()
    {
        var estimate = CandidateSizingCalculator.Evaluate(Qwen27b, 262_144, Profile(0));
        Assert.Equal(MemoryFitStatus.Assumed, estimate.Status);
        Assert.Null(estimate.FastMemoryMB);
    }
}
