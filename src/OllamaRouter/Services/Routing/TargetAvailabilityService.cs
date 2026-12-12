using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.Serialization;

namespace OllamaRouter.Services.Routing;

/// <inheritdoc cref="ITargetAvailabilityService"/>
public sealed class TargetAvailabilityService : ITargetAvailabilityService
{
    private readonly string stateFilePath;
    private readonly ILogger<TargetAvailabilityService> logger;
    private readonly Func<IReadOnlyList<RoutingTarget>> targetsProvider;
    private readonly Dictionary<string, bool> persistedFlags;
    private readonly Dictionary<RoutingTarget, bool> flags = new();
    private readonly object gate = new();

    public TargetAvailabilityService(
        string stateFilePath,
        IReadOnlyList<RoutingTarget> targets,
        ILogger<TargetAvailabilityService> logger)
        : this(stateFilePath, () => targets, logger)
    {
    }

    public TargetAvailabilityService(
        string stateFilePath,
        IOptionsMonitor<OllamaRouterOptions> options,
        ILogger<TargetAvailabilityService> logger)
        : this(
            stateFilePath,
            () => OllamaRouterServiceCollectionExtensions.BuildFleetTargets(options.CurrentValue),
            logger)
    {
    }

    private TargetAvailabilityService(
        string stateFilePath,
        Func<IReadOnlyList<RoutingTarget>> targetsProvider,
        ILogger<TargetAvailabilityService> logger)
    {
        this.stateFilePath = stateFilePath;
        this.targetsProvider = targetsProvider;
        this.logger = logger;

        // All targets default to enabled; the persisted state (if any) overrides them.
        persistedFlags = new Dictionary<string, bool>(LoadPersistedState(), StringComparer.OrdinalIgnoreCase);
        SyncTargetsLocked(DedupeCaseInsensitive(this.targetsProvider()));
    }

    public bool IsEnabled(RoutingTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Value))
        {
            return true;
        }

        lock (gate)
        {
            SyncTargetsLocked(DedupeCaseInsensitive(targetsProvider()));
            return flags.GetValueOrDefault(target, true);
        }
    }

    public TargetAvailabilitySnapshot GetSnapshot()
    {
        lock (gate)
        {
            var currentTargets = DedupeCaseInsensitive(targetsProvider());
            SyncTargetsLocked(currentTargets);
            var snapshot = new Dictionary<RoutingTarget, bool>(currentTargets.Count);
            foreach (var target in currentTargets)
            {
                snapshot[target] = flags.GetValueOrDefault(target, true);
            }
            return new TargetAvailabilitySnapshot(snapshot);
        }
    }

    public void Update(IReadOnlyDictionary<string, bool> flags)
    {
        lock (gate)
        {
            var currentTargets = DedupeCaseInsensitive(targetsProvider());
            SyncTargetsLocked(currentTargets);

            // Apply the matched flags in memory (the in-memory state is used by routing
            // decisions and the monitoring UI, and is always updated, even if the persistence
            // below fails: failsafe behavior). Unknown keys are ignored.
            foreach (var (name, value) in flags)
            {
                foreach (var target in currentTargets)
                {
                    if (string.Equals(target.Value, name, StringComparison.OrdinalIgnoreCase))
                    {
                        this.flags[target] = value;
                    }
                }
            }

            // Best-effort persistence of the full state as a flat { [targetName]: bool } object.
            try
            {
                var directory = Path.GetDirectoryName(stateFilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var state = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in currentTargets)
                {
                    state[target.Value] = this.flags.TryGetValue(target, out var enabled) ? enabled : true;
                }

                File.WriteAllText(stateFilePath, JsonSerializer.Serialize(state, OllamaRouterJsonSerializerContext.Default.DictionaryStringBoolean));
                persistedFlags.Clear();
                foreach (var (name, enabled) in state)
                {
                    persistedFlags[name] = enabled;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to persist target availability to {StateFilePath}: {Flags}", stateFilePath, string.Join(", ", this.flags.Select(pair => $"{pair.Key}={pair.Value}")));
            }
        }

        logger.LogInformation("Targets updated via monitoring UI: {Flags}", string.Join(", ", flags.Select(pair => $"{pair.Key}={pair.Value}")));
    }

    private void SyncTargetsLocked(IReadOnlyList<RoutingTarget> currentTargets)
    {
        var activeSet = new HashSet<RoutingTarget>(currentTargets);
        foreach (var target in currentTargets)
        {
            EnsureTargetInitialized(target);
        }

        foreach (var existing in flags.Keys.ToList())
        {
            if (!activeSet.Contains(existing))
            {
                flags.Remove(existing);
                persistedFlags.Remove(existing.Value);
            }
        }
    }

    private bool EnsureTargetInitialized(RoutingTarget target)
    {
        if (flags.TryGetValue(target, out var existing))
        {
            return existing;
        }

        var enabled = persistedFlags.TryGetValue(target.Value, out var persisted) ? persisted : true;
        flags[target] = enabled;
        return enabled;
    }

    // Case-insensitive dedup so a target configured with a different casing (or Cloud
    // appearing both in the list and as the pseudo-target) maps to a single slot.
    private static IReadOnlyList<RoutingTarget> DedupeCaseInsensitive(IEnumerable<RoutingTarget> targets) =>
        targets
            .Where(target => !string.IsNullOrWhiteSpace(target.Value))
            .DistinctBy(target => target.Value, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Reads the persisted state file without touching the in-memory flags; a missing or
    // corrupt file yields an empty dictionary (all targets stay enabled: failsafe behavior).
    private Dictionary<string, bool> LoadPersistedState()
    {
        lock (gate)
        {
            try
            {
                if (File.Exists(stateFilePath))
                {
                    return JsonSerializer.Deserialize(File.ReadAllText(stateFilePath), OllamaRouterJsonSerializerContext.Default.DictionaryStringBoolean)
                        ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to read target availability from {StateFilePath}; all targets will be considered enabled.", stateFilePath);
            }
        }

        return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    }
}
