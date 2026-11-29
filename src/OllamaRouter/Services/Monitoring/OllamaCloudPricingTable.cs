namespace OllamaRouter.Services.Monitoring;

/// <summary>
/// The canonical Ollama Cloud per-model pricing table (task #176): the embedded baseline
/// (<c>Resources/ollama-cloud-pricing.json</c>), the optional user override file
/// (<c>config/ollama-cloud-pricing.json</c>) and the scraper output
/// (<c>scripts/scrape_ollama_cloud_pricing.py</c>) all share this exact shape.
/// <para>
/// All prices are USD per 1,000,000 tokens (ollama.com's "Prices are per million tokens");
/// a <c>null</c> rate means the rate is not offered for that model on the site. Model keys
/// are the canonical <c>/library/&lt;name&gt;</c> names verbatim (tags preserved, e.g.
/// <c>gpt-oss:20b</c>). <see cref="OllamaCloudModelPricing.OffPeak"/> is present ONLY for
/// models with an off-peak row on the site; the resolver deliberately uses peak rates
/// (off-peak is time-of-day dependent).
/// </para>
/// <para>
/// Read through the source-generated <c>OllamaRouterJsonSerializerContext</c> only (AOT-safe);
/// unknown properties are ignored on read (forward-compatible). A non-object root or invalid
/// JSON in the user override file is fail-open (the caller keeps its last valid snapshot).
/// </para>
/// </summary>
public sealed class OllamaCloudPricingTable
{
    /// <summary>Schema version of the table (currently 1).</summary>
    public int? SchemaVersion { get; set; }

    /// <summary>Source URL the table was scraped from (e.g. https://ollama.com/cloud).</summary>
    public string? Source { get; set; }

    /// <summary>UTC scrape timestamp (ISO-8601, date precision) as a string.</summary>
    public string? ScrapedAt { get; set; }

    /// <summary>Currency code of the table prices (e.g. "USD").</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Per-model rates keyed by the canonical model name. A table parsed from a valid-but-empty
    /// object (no <c>"models"</c> key) has <see langword="null"/> here (treated as an empty table by
    /// the service). A non-object root or invalid JSON THROWS during deserialization; the
    /// <c>ModelPricingService</c> catches that and keeps its last valid snapshot (fail-open).
    /// </summary>
    public Dictionary<string, OllamaCloudModelPricing>? Models { get; set; }
}

/// <summary>
/// One model's pricing entry of an <see cref="OllamaCloudPricingTable"/> (task #176): the
/// peak per-1M-token USD rates (input / cached-input / output) plus an optional nested
/// <see cref="OffPeak"/> object for models that have a separate off-peak row on the site.
/// The resolver uses ONLY the peak rates; <see cref="OffPeak"/> is informational
/// (lossless capture, no schema churn when ollama.com changes off-peak).
/// </summary>
public sealed class OllamaCloudModelPricing
{
    /// <summary>Peak input price per 1,000,000 tokens (null = not offered).</summary>
    public double? InputPricePerMillion { get; set; }

    /// <summary>Peak cached-input price per 1,000,000 tokens (null = not offered).</summary>
    public double? CachedInputPricePerMillion { get; set; }

    /// <summary>Peak output price per 1,000,000 tokens (null = not offered).</summary>
    public double? OutputPricePerMillion { get; set; }

    /// <summary>
    /// Optional off-peak rates (present ONLY for models with an off-peak row on the site).
    /// Never consulted by the resolver (peak rates are the conservative baseline).
    /// </summary>
    public OllamaCloudModelPricing? OffPeak { get; set; }
}
