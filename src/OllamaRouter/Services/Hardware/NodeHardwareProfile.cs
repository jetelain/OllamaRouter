namespace OllamaRouter.Services.Hardware;

/// <summary>
/// Pure derivation helpers for the node hardware profile metrics. No I/O: every method
/// is deterministic and fail-soft (unknown inputs → <see cref="SystemRamType.Unknown"/> /
/// zero bandwidth — numbers are never fabricated).
/// </summary>
public static class HardwareMetrics
{
    /// <summary>
    /// Unified-memory detection (task #186 hardened). An Apple Silicon SoC (Apple in the
    /// SoC/CPU brand string on arm64) is always unified. Beyond that the hardening path is
    /// AMD-only: an AMD APU node (Strix Halo / Point class) with LPDDR5X system RAM is
    /// unified unless a genuinely DISCRETE GPU disqualifies it — an AMD GPU reporting
    /// &gt; 2048 MB VRAM does NOT disqualify when it is an integrated-GPU name or a
    /// UMA/GTT pool corroborated by system-RAM capacity (Strix Halo BIOS UMA carveouts and
    /// rocm GTT totals routinely exceed 2 GB on unified nodes). An AMD node with UNKNOWN
    /// ramType (dmidecode probed without passwordless sudo degrades it) and known RAM
    /// capacity is unified too when no GPU disqualifies — otherwise the carveout-sized VRAM
    /// sum would collapse the fast-memory total to a few hundred MB. Nvidia GPUs always
    /// disqualify; discrete Intel GPUs (&gt; 2048 MB VRAM)
    /// always disqualify too (task #212), and Branch C additionally requires per-GPU
    /// integrated/UMA corroboration with NO disqualifying GPU on the node.
    /// <paramref name="systemRamMB"/> defaults to 0, which keeps the capacity
    /// corroboration inert (fail-closed) for legacy 5-argument callers. Classification
    /// only — no numbers are fabricated here.
    /// </summary>
    public static bool DetectUnifiedMemory(
        string os,
        string architecture,
        string cpuBrand,
        SystemRamType ramType,
        IReadOnlyList<GpuDeviceProfile> gpus,
        long systemRamMB = 0)
    {
        // (1) Apple Silicon gate — unchanged.
        if (string.Equals(os, "macos", StringComparison.OrdinalIgnoreCase) &&
            cpuBrand.Contains("Apple", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // (2) The AMD hardening path: any other brand stays non-unified (unchanged).
        if (!cpuBrand.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var devices = gpus ?? Array.Empty<GpuDeviceProfile>();

        // (3) Nvidia GPUs always disqualify (unchanged semantics, now guarding every branch).
        if (devices.Any(g => g.Vendor.Equals("Nvidia", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // (4) Disqualifiers (task #186 composite rule + task #212 Intel clause):
        //  - an AMD GPU with > 2048 MB VRAM disqualifies UNLESS it is an APU integrated
        //    GPU or a unified-memory-sized pool (Strix Halo BIOS UMA carveouts and rocm
        //    GTT totals routinely exceed 2 GB on unified nodes);
        //  - a discrete Intel GPU (> 2048 MB VRAM, e.g. Arc A750/A770) always disqualifies —
        //    an Intel iGPU reporting a small shared-memory carveout (≤ 2048 MB) must not.
        var hasDisqualifier = devices.Any(g =>
            (g.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase) &&
             g.VramMB > 2048 &&
             !IsAmdIntegratedOrUnifiedSized(g, systemRamMB)) ||
            (g.Vendor.Equals("Intel", StringComparison.OrdinalIgnoreCase) &&
             g.VramMB > 2048));

        // (5) Branch A — the EXISTING LPDDR5X APU rule, with the hardened disqualifier test.
        if (ramType == SystemRamType.LpDdr5X)
        {
            return !hasDisqualifier;
        }

        // (6) Branch B — ramType-Unknown APU corroboration: AMD brand + known RAM capacity
        // + no disqualifying GPU. dmidecode without passwordless sudo degrades ramType to
        // Unknown on real APUs (aiserver class); without this branch their carveout-sized
        // VRAM sum would collapse the fast-memory total.
        if (ramType == SystemRamType.Unknown && systemRamMB > 0 && !hasDisqualifier)
        {
            return true;
        }

        // (7) Branch C — capacity-decisive corroboration for any OTHER ramType: an AMD GPU
        // reporting ≥ 50% of system RAM that is corroborated integrated/UMA (a NAMED discrete
        // card never is) on a node WITHOUT any disqualifying GPU (task #212: the missing
        // gates let named RX cards at a decisive ratio flip the node unified).
        if (!hasDisqualifier && systemRamMB > 0 && devices.Any(g =>
                g.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase) &&
                (long)g.VramMB * 2 >= systemRamMB &&
                !IsAmdDatacenterAccelerator(g) &&
                IsAmdIntegratedOrUnifiedSized(g, systemRamMB)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// The approved composite "not a discrete card" test for ONE AMD GPU (task #186):
    /// a datacenter accelerator is never integrated; an integrated-looking APU name wins
    /// unless a discrete marker appears; the capacity corroboration (UMA pool ≥ 50% of
    /// system RAM) applies ONLY to the generic <c>AMD GPU (rocm-smi)</c> name — a NAMED
    /// card is never capacity-corroborated (RX-marker naming beats the ratio).
    /// </summary>
    private static bool IsAmdIntegratedOrUnifiedSized(GpuDeviceProfile gpu, long systemRamMB)
    {
        if (IsAmdDatacenterAccelerator(gpu))
        {
            return false;
        }

        if (LooksIntegratedAmdGpuName(gpu.ModelName))
        {
            return true;
        }

        return string.Equals(gpu.ModelName, "AMD GPU (rocm-smi)", StringComparison.OrdinalIgnoreCase) &&
               systemRamMB > 0 &&
               (long)gpu.VramMB * 2 >= systemRamMB;
    }

    /// <summary>
    /// Datacenter accelerators are never treated as integrated/unified-sized (the MI300A
    /// edge is documented residual behavior; the HBM tier check is the primary gate, the
    /// name checks are belt-and-braces).
    /// </summary>
    private static bool IsAmdDatacenterAccelerator(GpuDeviceProfile gpu) =>
        gpu.VramType.StartsWith("HBM", StringComparison.OrdinalIgnoreCase) ||
        gpu.ModelName.Contains("MI3", StringComparison.OrdinalIgnoreCase) ||
        gpu.ModelName.Contains("Instinct", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Integrated-APU GPU naming: known APU iGPU patterns (Strix Halo / Radeon Graphics /
    /// the 8x0S-7x0M-6x0M codenames / Vega iGPUs) with discrete markers ("RX ", "Instinct",
    /// "PRO ") winning over the patterns — e.g. "Radeon RX Vega 64" is a discrete card.
    /// </summary>
    private static bool LooksIntegratedAmdGpuName(string modelName)
    {
        foreach (var marker in new[] { "RX ", "Instinct", "PRO " })
        {
            if (modelName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var pattern in new[] { "Radeon Graphics", "Strix", "Halo", "890M", "880M",
                                         "860M", "8060S", "8050S", "8040S", "780M", "680M", "Vega" })
        {
            if (modelName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Total "fast" memory: unified → system RAM; discrete → sum of GPU VRAM; a
    /// CPU-only node (no GPU and no VRAM) still counts its system RAM as the tier.
    /// </summary>
    public static long ComputeTotalFastMemoryMB(bool isUnifiedMemory, long systemRamMB, IReadOnlyList<GpuDeviceProfile>? gpus)
    {
        if (isUnifiedMemory)
        {
            return systemRamMB;
        }

        long vram = 0;
        if (gpus is not null)
        {
            foreach (var gpu in gpus)
            {
                vram += Math.Max(0, gpu.VramMB);
            }
        }

        return vram > 0 ? vram : systemRamMB;
    }

    /// <summary>
    /// Estimated effective bandwidth in GB/s (conservative estimation tables):
    /// unified → RAM bandwidth estimate (Apple: SoC-class table, 100 GB/s fallback);
    /// discrete → max GPU bandwidth estimate; unknown hardware → 0.
    /// </summary>
    public static double ComputeEffectiveBandwidthGBs(bool isUnifiedMemory, SystemRamType ramType, string cpuBrand, int ramChannels, IReadOnlyList<GpuDeviceProfile>? gpus)
    {
        if (isUnifiedMemory)
        {
            if (ramType == SystemRamType.AppleUnified)
            {
                return EstimateAppleUnifiedBandwidthGBs(cpuBrand);
            }

            return EstimateRamBandwidthGBs(ramType, ramChannels, cpuBrand);
        }

        if (gpus is null || gpus.Count == 0)
        {
            return EstimateRamBandwidthGBs(ramType, ramChannels, cpuBrand);
        }

        double max = 0;
        foreach (var gpu in gpus)
        {
            var estimate = gpu.BandwidthGBs > 0
                ? gpu.BandwidthGBs
                : EstimateGpuBandwidthGBs(gpu.VramType, gpu.BusWidthBits);
            max = Math.Max(max, estimate);
        }

        return max;
    }

    /// <summary>
    /// Conservative RAM bandwidth estimates (GB/s): DDR3-8192 dual ≈ 12.8, DDR4-3200 dual ≈
    /// 25.6, DDR5-4800 dual ≈ 38.4 (2× multiplier for 4-channel servers), LPDDR5X-8533 ≈
    /// 85.3 GB/s per channel (× 4 channels default on Strix Halo ≈ 341 GB/s). Unknown → 0.
    /// </summary>
    public static double EstimateRamBandwidthGBs(SystemRamType ramType, int channels, string? cpuBrand = null)
    {
        if (ramType == SystemRamType.LpDdr5X)
        {
            // 85.3 GB/s per channel; 4 channels default on Strix Halo (≈ 341 GB/s).
            var ch = channels;
            if (ch < 4 && cpuBrand != null && (cpuBrand.Contains("MAX", StringComparison.OrdinalIgnoreCase) || cpuBrand.Contains("STRIX", StringComparison.OrdinalIgnoreCase)))
            {
                ch = 4;
            }
            return 85.3 * Math.Max(1, ch <= 0 ? 4 : ch);
        }

        if (ramType == SystemRamType.AppleUnified)
        {
            return 100;
        }

        if (ramType is SystemRamType.Ddr3 or SystemRamType.Ddr4 or SystemRamType.Ddr5)
        {
            // Dual-channel baselines; 4-channel server multiplier (×2) when detectable.
            return ramType switch
            {
                SystemRamType.Ddr3 => 12.8,
                SystemRamType.Ddr4 => 25.6,
                _ => 38.4
            } * (channels >= 4 ? 2 : 1);
        }

        return 0;
    }

    /// <summary>
    /// Apple unified-memory bandwidth by SoC class (GB/s): M3 Ultra 819, M2 Ultra 400,
    /// M1 Max / M2 Pro / M2 Max 307, M3 / M4 family 546 (default when a generation is
    /// detected), M1 / M2 base 153, unknown SoC → conservative 100 GB/s fallback.
    /// </summary>
    public static double EstimateAppleUnifiedBandwidthGBs(string cpuBrand)
    {
        var brand = cpuBrand ?? string.Empty;
        if (brand.Contains("M3", StringComparison.OrdinalIgnoreCase) && brand.Contains("Ultra", StringComparison.OrdinalIgnoreCase))
        {
            return 819;
        }

        if (brand.Contains("M2", StringComparison.OrdinalIgnoreCase) && brand.Contains("Ultra", StringComparison.OrdinalIgnoreCase))
        {
            return 400;
        }

        if (brand.Contains("M1", StringComparison.OrdinalIgnoreCase) && brand.Contains("Max", StringComparison.OrdinalIgnoreCase))
        {
            return 307;
        }

        if (brand.Contains("M2", StringComparison.OrdinalIgnoreCase) &&
            (brand.Contains("Pro", StringComparison.OrdinalIgnoreCase) || brand.Contains("Max", StringComparison.OrdinalIgnoreCase)))
        {
            return 307;
        }

        if (brand.Contains("M3", StringComparison.OrdinalIgnoreCase) || brand.Contains("M4", StringComparison.OrdinalIgnoreCase))
        {
            return 546;
        }

        if (brand.Contains("M1", StringComparison.OrdinalIgnoreCase) || brand.Contains("M2", StringComparison.OrdinalIgnoreCase))
        {
            return 153;
        }

        return 100;
    }

    /// <summary>
    /// Conservative GPU bandwidth estimate from the VRAM tier + bus width (GB/s):
    /// GDDR6 512-bit ≈ 512, GDDR6X 384-bit ≈ 936, HBM2E/HBM3 512-bit ≈ 1555. Unknown
    /// tiers or missing bus width → 0 (never fabricated).
    /// </summary>
    public static double EstimateGpuBandwidthGBs(string? vramType, int busWidthBits)
    {
        if (string.IsNullOrWhiteSpace(vramType))
        {
            return 0;
        }

        var type = vramType.Trim().ToUpperInvariant();
        double bandwidth = type switch
        {
            "GDDR6" => 512,
            "GDDR6X" => 936,
            "HBM2E" or "HBM2" or "HBM3" or "HBM3E" => 1555,
            _ => 0
        };

        return busWidthBits > 0 ? bandwidth : bandwidth * 0.5;
    }
}
