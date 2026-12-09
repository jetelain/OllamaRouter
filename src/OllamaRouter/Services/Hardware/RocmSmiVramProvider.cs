using System.Text.Json;
using OllamaRouter.Services.Process;

namespace OllamaRouter.Services.Hardware;

/// <summary>
/// Queries <c>rocm-smi --showmeminfo vram --json</c> (Linux, ROCm) to get the free VRAM in MB,
/// summed across all detected AMD GPUs. Returns 0 if the tool is not available or on any
/// parsing failure. Both rocm-smi JSON schemas are supported (task #212): the modern schema
/// ("VRAM Total Memory (B)" / "VRAM Total Used Memory (B)", quoted byte strings or bare JSON
/// numbers, converted to MB) and the legacy schema (KB values). Per card, the modern fields are
/// tried FIRST (a single rocm-smi release emits exactly one schema), then the legacy
/// <c>vram_free</c> field, then legacy <c>vram_total</c> − <c>vram_used</c>.
/// </summary>
internal sealed class RocmSmiVramProvider : IGpuVramProvider
{
    private const int TimeoutMs = 5000;

    private readonly IProcessRunner _processRunner;

    public RocmSmiVramProvider(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public int GetFreeVramMB()
    {
        try
        {
            var result = _processRunner.Run("rocm-smi", "--showmeminfo vram --json", TimeoutMs);
            if (!result.Succeeded)
            {
                return 0;
            }

            using var document = JsonDocument.Parse(result.StdOut);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            int totalFreeMB = 0;
            foreach (var card in root.EnumerateObject())
            {
                if (!card.Name.StartsWith("card", StringComparison.Ordinal) || card.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Modern schema first (task #212): byte-string fields. An unparseable/absent
                // "VRAM Total Used Memory (B)" is treated as 0 (all free — fail-soft, never
                // fabricated).
                if (TryGetRawLong(card.Value, "VRAM Total Memory (B)", out long totalBytes))
                {
                    long usedBytes = TryGetRawLong(card.Value, "VRAM Total Used Memory (B)", out long used) ? used : 0;
                    totalFreeMB += (int)(Math.Max(0, totalBytes - usedBytes) / 1024 / 1024);
                }
                else if (TryGetRawLong(card.Value, "vram_free", out long freeKB))
                {
                    totalFreeMB += (int)(Math.Max(0, freeKB) / 1024);
                }
                else if (TryGetRawLong(card.Value, "vram_total", out long totalKB) && TryGetRawLong(card.Value, "vram_used", out long usedKB))
                {
                    totalFreeMB += (int)(Math.Max(0, totalKB - usedKB) / 1024);
                }
            }

            return totalFreeMB;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Lenient numeric extraction from a rocm-smi JSON card object: JSON numbers AND quoted
    /// numeric strings are both accepted (rocm-smi emits quoted strings in both the modern
    /// byte schema and the legacy KB schema, depending on version).
    /// </summary>
    private static bool TryGetRawLong(JsonElement card, string propertyName, out long value)
    {
        value = 0;
        if (!card.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        string raw = property.ValueKind switch
        {
            JsonValueKind.Number => property.GetRawText(),
            JsonValueKind.String => property.GetString() ?? string.Empty,
            _ => string.Empty
        };

        return long.TryParse(raw.Trim(), out value);
    }
}
