using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;

namespace OllamaRouter.Options;

/// <summary>
/// <see cref="IPostConfigureOptions{TOptions}"/> that re-applies the bind-time normalization
/// clamps (<see cref="OllamaRouterOptions.Normalize()"/> +
/// <see cref="OllamaRouterOptions.DynamicContext"/>'s <c>Normalize()</c>) after every options
/// bind and every configuration reload (first access and each change-token rebind of
/// <c>IOptionsMonitor&lt;OllamaRouterOptions&gt;</c>).
/// <para>
/// This matters for the layered user configuration (<c>config/config.json</c>,
/// <c>reloadOnChange</c>): a partial user-file update re-binds a FRESH instance per change, so
/// without this post-configuration the negative-value clamps (context fit margin,
/// auto-shrink cooldown/idle timeout, token-metrics CSV max files, preload keep-alives) would
/// not be re-applied to the reloaded instance.
/// </para>
/// <para>
/// Both <c>Normalize()</c> calls are idempotent: already-clamped values are below the clamp
/// thresholds' trigger conditions, so double invocation (first bind + each reload) never
/// discards a user-set value that was already normalized.
/// </para>
/// </summary>
public sealed class OllamaRouterOptionsNormalizer : IPostConfigureOptions<OllamaRouterOptions>
{
    private readonly IConfiguration? _configuration;

    /// <summary>Creates a normalizer without configuration-layer targets truncation.</summary>
    public OllamaRouterOptionsNormalizer()
        : this(null)
    {
    }

    /// <summary>Creates a normalizer that also honors an explicit user <c>OllamaRouter:Targets</c> array length.</summary>
    public OllamaRouterOptionsNormalizer(IConfiguration? configuration)
    {
        _configuration = configuration;
    }

    /// <inheritdoc />
    public void PostConfigure(string? name, OllamaRouterOptions options)
    {
        ApplyUserTargetsCount(options, _configuration);
        options.Normalize();
        options.DynamicContext.Normalize();
    }

    internal static void ApplyUserTargetsCount(OllamaRouterOptions options, IConfiguration? configuration)
    {
        if (configuration is null || HasHigherPriorityTargetsOverride(configuration))
        {
            return;
        }

        if (int.TryParse(
                configuration[RouterConfigurationSources.UserTargetsCountKey],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var userTargetsCount) &&
            userTargetsCount >= 0 &&
            options.Targets.Count > userTargetsCount)
        {
            if (userTargetsCount == 0)
            {
                options.Targets.Clear();
            }
            else
            {
                while (options.Targets.Count > userTargetsCount)
                {
                    options.Targets.RemoveAt(options.Targets.Count - 1);
                }
            }
        }
    }

    private static bool HasHigherPriorityTargetsOverride(IConfiguration configuration)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        var providers = root.Providers as IList<IConfigurationProvider> ?? root.Providers.ToList();
        var userIndex = -1;
        for (var i = providers.Count - 1; i >= 0; i--)
        {
            if (providers[i] is RouterConfigurationSources.UserJsonConfigurationProvider)
            {
                userIndex = i;
                break;
            }
        }

        if (userIndex < 0)
        {
            return false;
        }

        for (var i = userIndex + 1; i < providers.Count; i++)
        {
            if (providers[i].GetChildKeys([], "OllamaRouter:Targets").Any())
            {
                return true;
            }
        }

        return false;
    }
}
