namespace OllamaRouter.Endpoints.RouterApi.Models;

/// <summary>
/// Single source of truth for the Ollama Cloud model-name convention (task #180): a cloud
/// model is a <c>name[:tag]</c> reference whose tag — the part after the LAST <c>:</c> — ends
/// with <c>cloud</c> (OrdinalIgnoreCase). That is the <c>CloudModel</c> configuration
/// convention (<c>glm-5.3-flash:cloud</c>, <c>deepseek-v3.1:671b-cloud</c>) which
/// <c>CloudRelayResolver</c> routes on and the Setup Wizard Step 3 dropdown expects; ordinary
/// tags (<c>llama3:8b</c>, <c>qwen2.5:7b-instruct</c>) never match.
/// <para>
/// Lives in the client SDK (the shared wire-contract home, the <see cref="ModelPullNaming"/>
/// precedent) so the server (the ollama.com catalog service), the app (the wizard) and the
/// CLI all share the exact same predicate + normalizer.
/// </para>
/// </summary>
public static class CloudModelNaming
{
    private const string CloudTagSuffix = "cloud";

    /// <summary>
    /// True iff <paramref name="name"/> contains <c>:</c> and the part after the LAST
    /// <c>:</c> is non-empty and ends with <c>cloud</c> (OrdinalIgnoreCase) — the canonical
    /// cloud-name predicate (cross-referenced by
    /// <c>WizardCloudStepViewModel.IsCloudModelName</c>, the app-side test shim).
    /// </summary>
    public static bool IsCloudModelName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var index = name.LastIndexOf(':');
        return index >= 0
            && name.Length - index > 1
            && name[(index + 1)..].EndsWith(CloudTagSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalizes a raw <c>ollama.com/api/tags</c> catalog name to the cloud convention so
    /// every result passes <see cref="IsCloudModelName"/>:
    /// <list type="bullet">
    /// <item>untagged <c>glm-5.3</c> → <c>glm-5.3:cloud</c></item>
    /// <item>tagged non-cloud <c>deepseek-v4-pro:0813</c> → <c>deepseek-v4-pro:0813-cloud</c></item>
    /// <item>trailing-colon edge <c>foo:</c> (empty tag) → <c>foo:cloud</c></item>
    /// <item>already-cloud <c>glm-5.3-flash:cloud</c> / <c>...:CLOUD</c> → unchanged
    /// (idempotent, OrdinalIgnoreCase)</item>
    /// <item>null/blank → null (the caller skips the entry)</item>
    /// </list>
    /// </summary>
    public static string? ToCloudModelName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        var name = rawName.Trim();
        var index = name.LastIndexOf(':');
        if (index < 0)
        {
            return name + ":" + CloudTagSuffix;
        }

        var tag = name[(index + 1)..];
        if (tag.Length == 0)
        {
            // "foo:" (empty tag) → "foo:cloud".
            return name + CloudTagSuffix;
        }

        if (tag.EndsWith(CloudTagSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return name; // already cloud-shaped — idempotent
        }

        return name + "-" + CloudTagSuffix;
    }
}
