using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaRouter.Configuration;
using OllamaRouter.Converters;
using OllamaRouter.Endpoints;
using OllamaRouter.Middleware;
using OllamaRouter.Options;
using OllamaRouter.ReverseProxy;
using OllamaRouter.Security;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services;
using OllamaRouter.Services.ContextSizing;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.ModelUninstall;
using OllamaRouter.Services.Preload;
using OllamaRouter.Services.Models;
using OllamaRouter.Services.Process;
using OllamaRouter.Services.Routing;
using OllamaRouter.Services.Benchmarking;
using Pmad.LocalApi.Security;
using OllamaRouter.Services.Clients;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Recommendations;
using OllamaRouter.Services.Wallets;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace OllamaRouter.Extensions;

/// <summary>
/// Hosts the full OllamaRouter service registration and request pipeline behind two small
/// extension methods so the production <c>Program.cs</c> and the in-process integration test
/// harness share the exact same wiring (behavior-preserving extraction, Phase 5).
/// <para>
/// <see cref="AddOllamaRouter(IServiceCollection, OllamaRouterOptions, string?, bool, TimeSpan?, TimeSpan?)"/>
/// registers YARP (from <see cref="OllamaReverseProxyConfig.Build"/>), the HTTP forwarder, the
/// routing decision pipeline, the liveness prober, the execution tracker, the model-capability
/// engine and every other singleton that <c>Program.cs</c> used to register inline. The
/// <paramref name="stateDirectory"/> parameter relocates the on-disk state files
/// (<c>targets.json</c>, <c>activity-statistics.json</c>) so test hosts never touch real user
/// state; <paramref name="reprobeInterval"/> and <paramref name="onlineCacheTtl"/> are optional
/// overrides for the liveness prober (tests inject a short re-probe interval for fast rejoin).
/// </para>
/// </summary>
public static class OllamaRouterServiceCollectionExtensions
{
    /// <summary>
    /// Registers the complete OllamaRouter service graph, binding <see cref="OllamaRouterOptions"/>
    /// from <paramref name="configuration"/> for LIVE runtime rebinding: every service, the
    /// middleware and the endpoint handlers consume <c>IOptionsMonitor&lt;OllamaRouterOptions&gt;</c>
    /// (never a static <c>IOptions</c> snapshot), so an on-disk change of the layered user
    /// configuration (<c>config/config.json</c>, <c>reloadOnChange</c>) is re-bound on the next
    /// dispatch / loop iteration without a process restart.
    /// <para>
    /// A one-shot STARTUP snapshot of the same section is still resolved for the registration-time
    /// structural artifacts that cannot (by design) be rebuilt at runtime:
    /// the state-directory files, the YARP route/cluster memory config, the per-target keyed
    /// stores, the <see cref="ITokenEstimator"/> engine singleton and the probe client timeout.
    /// Those remain startup-scoped: changing fleet membership (adding/removing targets), target
    /// <c>Url</c>/<c>RouterUrl</c>, <c>BindAddress</c> or the <c>TokenEstimator</c> engine requires
    /// a process restart (YARP dynamic configuration is a separate feature). EXCEPTION (task
    /// #19): the Setup API (<c>POST/PUT/DELETE /api/router/targets</c>, <c>PUT /api/router/config</c>,
    /// via <c>IRouterConfigPersistence</c>) makes membership + target-Url changes effective without
    /// a restart on the inference (completion) dispatch path (the middleware resolves the
    /// candidate list live from the options per request); YARP passthrough paths keep the startup
    /// route/cluster table until the follow-up "YARP dynamic topology" task.
    /// </para>
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">The layered application configuration (factory
    /// <c>appsettings.json</c> + user <c>config/config.json</c>); the <c>OllamaRouter</c> section is
    /// bound into <c>IOptionsMonitor&lt;OllamaRouterOptions&gt;</c> and re-normalized on every rebind
    /// by <see cref="OllamaRouterOptionsNormalizer"/>.</param>
    /// <param name="stateDirectory">
    /// Directory for the persisted state files. Defaults to
    /// <c>%LOCALAPPDATA%\OllamaRouter</c> (production); tests pass a temp directory.
    /// </param>
    /// <param name="enableTui">
    /// When false, disables the in-terminal activity monitor (mirrors the <c>--no-tui</c> flag)
    /// via a <c>PostConfigure</c> that is enforced on every bind/reload.
    /// </param>
    /// <param name="reprobeInterval">Optional liveness re-probe interval override (default 10 s).</param>
    /// <param name="onlineCacheTtl">Optional Online-verdict TTL override (default 15 s).</param>
    /// <param name="probeTimeout">Optional liveness probe HTTP client timeout override (default 3.5 s).</param>
    public static IServiceCollection AddOllamaRouter(
        this IServiceCollection services,
        IConfiguration configuration,
        string? stateDirectory = null,
        bool enableTui = true,
        TimeSpan? reprobeInterval = null,
        TimeSpan? onlineCacheTtl = null,
        TimeSpan? probeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Dynamic options infrastructure: IOptionsMonitor re-binds when the reloadOnChange
        // change token fires; the normalizer re-applies the clamps on every bind/rebind.
        services.AddOptions();
        services.Configure<OllamaRouterOptions>(configuration.GetSection(OllamaRouterOptions.SectionName));
        services.AddSingleton<IPostConfigureOptions<OllamaRouterOptions>>(new OllamaRouterOptionsNormalizer(configuration));
        // Task #61 (maintainer decision 3): the bind-time unwrap of the per-target provider API
        // keys runs AFTER the normalizer (normalization never inspects key material). The
        // IKeyProtector registration below lives in AddOllamaRouterCore; this registration
        // resolves it lazily through the service provider so ordering is irrelevant here.
        services.AddSingleton<IPostConfigureOptions<OllamaRouterOptions>>(sp => new TargetApiKeyUnwrapPostProcessor(
            sp.GetService<IKeyProtector>(),
            sp.GetService<ICredentialStore>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<TargetApiKeyUnwrapPostProcessor>()));

        services.PostConfigure<OllamaRouterOptions>(opt =>
        {
            if (HasExplicitNullModelCatalogUrl(configuration))
            {
                opt.ModelCatalog.Url = null;
            }
        });

        if (!enableTui)
        {
            services.PostConfigure<OllamaRouterOptions>(opt => opt.TerminalMonitoring.Enabled = false);
        }

        // One-shot startup snapshot for the registration-time structural artifacts (state files,
        // YARP memory config, keyed stores, TokenEstimator engine, probe timeout) - see above.
        var startupOptions = configuration.GetSection(OllamaRouterOptions.SectionName).Get<OllamaRouterOptions>()
            ?? new OllamaRouterOptions();
        OllamaRouterOptionsNormalizer.ApplyUserTargetsCount(startupOptions, configuration);
        if (HasExplicitNullModelCatalogUrl(configuration))
        {
            startupOptions.ModelCatalog.Url = null;
        }
        startupOptions.Normalize();
        startupOptions.DynamicContext.Normalize();
        startupOptions.StateDirectory = ResolveEffectiveStateDirectory(startupOptions, stateDirectory);

        return AddOllamaRouterCore(
            services,
            startupOptions,
            stateDirectory,
            reprobeInterval,
            onlineCacheTtl,
            probeTimeout);
    }

    /// <summary>
    /// Registers the complete OllamaRouter service graph for <paramref name="options"/>.
    /// <para>
    /// Backwards-compatible instance overload (unit tests, mesh fleet): <paramref name="options"/>
    /// is registered as a singleton, as the static <c>IOptions&lt;OllamaRouterOptions&gt;</c> snapshot
    /// AND (via <c>TryAddSingleton</c>) as a live-by-reference
    /// <see cref="OllamaRouter.Options.FixedOptionsMonitor{TOptions}"/> so the identical service
    /// graph resolves <c>IOptionsMonitor&lt;OllamaRouterOptions&gt;</c> in every registration path.
    /// A caller-registered monitor (e.g. the test <c>TestOptionsMonitor&lt;T&gt;</c>) takes precedence
    /// because the monitor is added with <c>TryAddSingleton</c>.
    /// </para>
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="options">The resolved router options instance (bound from configuration in production,
    /// constructed directly by tests). Registered as <see cref="IOptions{TOptions}"/>.</param>
    /// <param name="stateDirectory">
    /// Directory for the persisted state files. Defaults to
    /// <c>%LOCALAPPDATA%\OllamaRouter</c> (production); tests pass a temp directory.
    /// </param>
    /// <param name="enableTui">
    /// When false, disables the in-terminal activity monitor (mirrors the <c>--no-tui</c> flag).
    /// </param>
    /// <param name="reprobeInterval">Optional liveness re-probe interval override (default 10 s).</param>
    /// <param name="onlineCacheTtl">Optional Online-verdict TTL override (default 15 s).</param>
    /// <param name="probeTimeout">Optional liveness probe HTTP client timeout override (default 3.5 s).</param>
    public static IServiceCollection AddOllamaRouter(
        this IServiceCollection services,
        OllamaRouterOptions options,
        string? stateDirectory = null,
        bool enableTui = true,
        TimeSpan? reprobeInterval = null,
        TimeSpan? onlineCacheTtl = null,
        TimeSpan? probeTimeout = null)
    {
        options.StateDirectory = ResolveEffectiveStateDirectory(options, stateDirectory);

        // Register the resolved options instance (not config-bound) so both production (where it was
        // already bound + normalized in Program.cs) and tests (constructed directly) share one value.
        services.AddSingleton(options);
        services.AddSingleton<IOptions<OllamaRouterOptions>>(MsOptions.Create(options));

        // Live-by-reference monitor for the same instance: the shared service graph consumes
        // IOptionsMonitor everywhere; a caller-registered monitor (tests) wins via TryAdd.
        services.TryAddSingleton<IOptionsMonitor<OllamaRouterOptions>>(_ => new FixedOptionsMonitor<OllamaRouterOptions>(options));

        if (!enableTui)
        {
            // The raw MsOptions.Create singleton does not run PostConfigure delegates, so the
            // --no-tui switch is applied directly to the shared instance (parity with the
            // configuration overload's PostConfigure, which re-enforces it on every rebind).
            options.TerminalMonitoring.Enabled = false;
        }

        return AddOllamaRouterCore(services, options, stateDirectory, reprobeInterval, onlineCacheTtl, probeTimeout);
    }

    private static bool HasExplicitNullModelCatalogUrl(IConfiguration configuration)
    {
        var section = configuration.GetSection($"{OllamaRouterOptions.SectionName}:ModelCatalog");
        foreach (var child in section.GetChildren())
        {
            if (string.Equals(child.Key, nameof(ModelCatalogOptions.Url), StringComparison.OrdinalIgnoreCase) &&
                child.Value is null &&
                !child.GetChildren().Any())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the effective on-disk state directory: the explicit override, else the
    /// options-level <c>StateDirectory</c>, else <c>%LOCALAPPDATA%\OllamaRouter\state</c>.
    /// </summary>
    private static string ResolveEffectiveStateDirectory(OllamaRouterOptions options, string? stateDirectory)
        => string.IsNullOrWhiteSpace(stateDirectory)
            ? (string.IsNullOrWhiteSpace(options.StateDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OllamaRouter", "state")
                : (Path.IsPathRooted(options.StateDirectory)
                    ? options.StateDirectory
                    : Path.Combine(AppContext.BaseDirectory, options.StateDirectory)))
            : stateDirectory;

    /// <summary>
    /// Shared registration core behind both <see cref="AddOllamaRouter"/> overloads.
    /// <paramref name="startupOptions"/> is a one-shot startup snapshot used for the
    /// registration-time structural artifacts only; every service SP factory resolves the live
    /// <c>IOptionsMonitor&lt;OllamaRouterOptions&gt;</c> instead.
    /// </summary>
    private static IServiceCollection AddOllamaRouterCore(
        IServiceCollection services,
        OllamaRouterOptions startupOptions,
        string? stateDirectory,
        TimeSpan? reprobeInterval,
        TimeSpan? onlineCacheTtl,
        TimeSpan? probeTimeout)
    {
        // startupOptions.StateDirectory was set by the caller overload before the core runs.
        var effectiveStateDirectory = startupOptions.StateDirectory!;

        services.ConfigureHttpJsonOptions(httpJsonOptions =>
        {
            httpJsonOptions.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default);
        });

        // Runtime OpenAPI document for the /api/router/ management API (task #51): the .NET 10
        // built-in generator (first-party Microsoft.AspNetCore.OpenApi package, AOT-safe) serves
        // GET /api/router/openapi.json. Schema resolution reads IOptions<JsonOptions> configured
        // above, so every DTO resolves through the source-generated context (named component
        // schemas, zero drift, no reflection).
        services.AddRouterOpenApi();

        // Code-based dynamic YARP configuration: routes/clusters generated from the live fleet
        // target list and rebuilt automatically on options reload or Setup API mutations.
        services.AddReverseProxy();
        services.AddSingleton<LiveYarpProxyConfigProvider>(sp =>
            new LiveYarpProxyConfigProvider(sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>()));
        services.AddSingleton<IProxyConfigProvider>(sp =>
            sp.GetRequiredService<LiveYarpProxyConfigProvider>());

        // Middleware-owned dispatch loop: a single HttpForwarder instance (YARP 2.3.0 has no DI-friendly
        // constructor); the dedicated proxy HttpClient + 15 min per-request ForwarderRequestConfig live on
        // the middleware (see OllamaRoutingMiddleware.ProxyClient).
        services.AddHttpForwarder();

        // Per-target failure streak tracker: singleton, thread-safe in-memory counter shared by the
        // routing decision service and the middleware's dispatch loop.
        services.AddSingleton<ITargetFailureStreakService, TargetFailureStreakService>();

        // Dynamic fleet configuration / Setup API (task #19): load-merge-atomic-write persistence
        // of the user config layer (config/config.json) + in-memory application to the shared
        // IOptionsMonitor-bound instance. Resolved defensively by the endpoint handlers
        // (IServiceProvider.GetService) so a minimal host without a host environment still serves
        // every endpoint; the IHostEnvironment lookup happens inside the constructor (bare
        // ServiceCollection hosts fall back to the assembly base directory).
        services.AddSingleton<IRouterConfigPersistence>(sp => new RouterConfigPersistence(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp,
            sp.GetService<ILoggerFactory>()?.CreateLogger<RouterConfigPersistence>(),
            sp.GetService<IKeyProtector>(),
            sp.GetService<ICredentialStore>()));

        // API key security (task #50; task #115: the primitives now come from
        // Pmad.LocalApi.Security): the at-rest protector is platform-selected at DI time via
        // KeyProtectorFactory.CreatePlatformDefault() (DPAPI-wrapped default key on Windows;
        // plain + 0600 permissions on Unix; unit tests inject a fake protector so real DPAPI is
        // never touched), the key store owns config/default-key.dat + config/api-keys.json
        // (lazy load, atomic writes) under the host's <ContentRoot>/config directory (same
        // fallback as RouterConfigPersistence) and the rotation service auto-rotates the stale
        // default key (class-based AddHostedService — the factory form trips the .NET 10
        // TryAddEnumerable type-validation, see below).
        services.AddSingleton<IKeyProtector>(_ => KeyProtectorFactory.CreatePlatformDefault());
        // Task #110: the OS credential store (Windows Credential Manager / macOS Keychain /
        // Linux Secret Service) via Pmad.KeySharp — the primary at-rest home of the OpenAI
        // target API keys. Singleton (thread-local native error state — safe from the HTTP
        // handlers + the options bind path); a bare test host that does not resolve it takes
        // the v1: IKeyProtector fallback everywhere (defensive GetService in the two SP
        // factories above).
        services.AddSingleton<ICredentialStore>(sp => new KeySharpCredentialStore(
            sp.GetService<ILoggerFactory>()?.CreateLogger<KeySharpCredentialStore>()));
        services.AddSingleton<IApiKeyStore>(sp =>
        {
            var environment = sp.GetService<IHostEnvironment>();
            var contentRoot = string.IsNullOrWhiteSpace(environment?.ContentRootPath)
                ? AppContext.BaseDirectory
                : environment.ContentRootPath;
            return new ApiKeyStore(
                Path.Combine(contentRoot, "config"),
                sp.GetRequiredService<IKeyProtector>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ApiKeyStore>());
        });
        services.AddHostedService<DefaultKeyRotationHostedService>();

        // Ollama Cloud per-model pricing (task #176): resolves each model's (Input, Cached,
        // Output) per-1M USD rates through the per-field cascade PricingOptions.Models >
        // external config/ollama-cloud-pricing.json (mtime hot-reload, fail-open) > embedded
        // Resources/ollama-cloud-pricing.json (AOT, loaded once) > global PricingOptions
        // fallback. The external file path is resolved at DI time with the exact IApiKeyStore
        // pattern above (IHostEnvironment.ContentRootPath → AppContext.BaseDirectory fallback),
        // so a bare test host without a host environment still resolves (embedded + config
        // sources only). The embedded baseline requires no external network access.
        // Task #177: the OpenAI-compatible /models pricing discovery store (in-memory,
        // upsert-only, never-clear) feeds the target-scoped ResolveModel(target, model)
        // cascade; populated as a side effect of the fleet aggregation's existing /models
        // harvests. Registered BEFORE the pricing service so the factory below can resolve it.
        services.AddSingleton<IModelPricingDiscoveryService, ModelPricingDiscoveryService>();
        services.AddSingleton<IModelPricingService>(sp =>
        {
            var environment = sp.GetService<IHostEnvironment>();
            var contentRoot = string.IsNullOrWhiteSpace(environment?.ContentRootPath)
                ? AppContext.BaseDirectory
                : environment.ContentRootPath;
            return new ModelPricingService(
                sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
                Path.Combine(contentRoot, "config", "ollama-cloud-pricing.json"),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ModelPricingService>(),
                sp.GetRequiredService<IModelPricingDiscoveryService>());
        });

        services.AddHttpClient<IOllamaModelCatalogClient, OllamaModelCatalogClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(4);
        });

        // Dedicated preload LOAD client (task #75): ONLY the bounded preload load call (POST
        // /api/generate, stream=false, empty prompt) rides this client — a large-model cold load
        // regularly exceeds the 4 s catalog bound above, so the load call gets its own
        // configurable timeout (OllamaRouterOptions.PreloadLoadTimeoutSeconds, default 120 s).
        // The (IServiceProvider, HttpClient) delegate reads the LIVE IOptionsMonitor, and
        // IHttpClientFactory.CreateClient re-runs the delegate on every call (a cheap new
        // wrapper over a pooled handler), so a config/config.json change of
        // PreloadLoadTimeoutSeconds applies to the NEXT load call without a restart; the
        // defensive > 0 guard covers options-overload hosts that skip Normalize(). Every other
        // catalog call (tags/show/ps, catalog seeding) keeps the untouched 4 s catalog client
        // above.
        services.AddHttpClient(OllamaModelCatalogClient.PreloadLoadClientName, (sp, client) =>
        {
            var seconds = sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>().CurrentValue.PreloadLoadTimeoutSeconds;
            client.Timeout = TimeSpan.FromSeconds(seconds > 0 ? seconds : OllamaRouterOptions.DefaultPreloadLoadTimeoutSeconds);
        })
        .ConfigurePrimaryHttpMessageHandler(_ => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) });

        // Dedicated liveness probe client: 3.5 s default timeout and a 10 s pooled-connection lifetime so a
        // sleeping-then-woken machine with a changed IP does not keep hitting dead pooled sockets.
        services.AddHttpClient("LivenessProbe", client =>
        {
            client.Timeout = probeTimeout ?? TimeSpan.FromMilliseconds(3500);
        })
        .ConfigurePrimaryHttpMessageHandler(_ =>
        {
            return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) };
        });
        services.AddMemoryCache();

        // Dedicated fleet hardware probe client: 3 s timeout + 10 s pooled-connection lifetime
        // (same shape as the liveness probe client) so an unreachable peer daemon never stalls
        // the fleet hardware endpoint beyond the per-probe budget.
        services.AddHttpClient("HardwareProbe", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(3);
        })
        .ConfigurePrimaryHttpMessageHandler(_ =>
        {
            return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) };
        });

        if (string.Equals(startupOptions.TokenEstimator, "Tiktoken", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<ITokenEstimator, TiktokenTokenEstimator>();
        }
        else
        {
            services.AddSingleton<ITokenEstimator, HeuristicTokenEstimator>();
        }
        services.AddGpuVramProviders();

        // Explicit factory so the Cloud handler resolves IOptions (the Enabled switch / DefaultModel
        // precedence would otherwise be silently ignored at runtime).
        services.AddTransient<CloudRoutingTargetHandler>(sp => new CloudRoutingTargetHandler(
            sp.GetRequiredService<ITargetAvailabilityService>(),
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<ILogger<CloudRoutingTargetHandler>>()));
        services.AddTransient<IRoutingDecisionService>(sp => new RoutingDecisionService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IModelCatalogCacheService>(),
            sp.GetRequiredService<ITargetLivenessService>(),
            sp.GetRequiredService<ITargetAvailabilityService>(),
            sp.GetRequiredService<ITargetExecutionTracker>(),
            sp.GetRequiredService<ModelCapabilityEngine>(),
            sp.GetRequiredService<CloudRoutingTargetHandler>(),
            sp.GetRequiredService<ILogger<RoutingDecisionService>>(),
            sp.GetRequiredService<ITargetFailureStreakService>(),
            sp.GetRequiredService<ISessionAffinityService>(),
            sp.GetRequiredService<IFleetHardwareService>(),
            sp.GetRequiredService<IRecommendationStore>()));
        // Multi-agent session/agent sticky-routing lease store: thread-safe singleton with a
        // sliding TTL (OllamaRouterOptions.SessionAffinityTtlMinutes, default 30 min) and a
        // bounded lazy sweep — shared by the decision service (Stage-2 bonus + rebinding) and
        // the middleware (header extraction, failover/liveness invalidation).
        services.AddSingleton<ISessionAffinityService, SessionAffinityService>();
        services.AddSingleton<IModelCatalogCacheService, ModelCatalogCacheService>();

        // Full Ollama Cloud catalog (task #180): the dedicated "OllamaCloudCatalog" client
        // carries a 5 s ClientTimeout + the codebase-standard 10 s PooledConnectionLifetime
        // (the LivenessProbe / HardwareProbe convention) so an unreachable ollama.com never
        // blocks the wizard's cloud-model dropdown past the bound. The service fail-softs on
        // every fetch failure (30-min live / 5-min empty / 24-h stale IMemoryCache slots).
        services.AddHttpClient("OllamaCloudCatalog", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        })
        .ConfigurePrimaryHttpMessageHandler(_ =>
        {
            return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) };
        });
        services.AddSingleton<IOllamaCloudCatalogService>(sp => new OllamaCloudCatalogService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("OllamaCloudCatalog"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<OllamaCloudCatalogService>>()));
        services.AddSingleton<IContextAutoShrinkManager>(sp => new ContextAutoShrinkManager(
            sp.GetRequiredService<ILogger<ContextAutoShrinkManager>>()));
        services.AddSingleton<IFleetAggregationService, FleetAggregationService>();

        // Fleet hardware topology store (singleton + targets-hardware.json persistence + hosted service).
        services.AddSingleton<FleetHardwareService>(sp => new FleetHardwareService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IHardwareProfileProvider>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("HardwareProbe"),
            sp.GetRequiredService<ILogger<FleetHardwareService>>(),
            Path.Combine(effectiveStateDirectory, "targets-hardware.json")));
        services.AddSingleton<IFleetHardwareService>(sp => sp.GetRequiredService<FleetHardwareService>());
        services.AddHostedService(sp => sp.GetRequiredService<FleetHardwareService>());
        services.AddSingleton<ModelCapabilityEngine>();
        services.AddSingleton<IOllamaProcessLauncher, OllamaProcessLauncher>();

        // Model pre-load (task #44; task #75): the router-owned, stateless/idempotent model
        // warm-up (selection reuses the capability stack). The bounded load call rides the
        // dedicated "PreloadLoad" client registered above (timeout = PreloadLoadTimeoutSeconds,
        // default 120 s, LIVE) while the /api/ps residency confirmation keeps the 4 s catalog
        // client — a stalled daemon never holds a preload request past the load bound + one
        // short poll. All enrichment dependencies are nullable-tolerant so minimal test hosts
        // keep working (defensive, like every other endpoint in this graph).
        services.AddSingleton<IModelPreloadService>(sp => new ModelPreloadService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IOllamaModelCatalogClient>(),
            sp.GetService<IModelCatalogCacheService>(),
            sp.GetService<ModelCapabilityEngine>(),
            sp.GetService<ITargetLivenessService>(),
            sp.GetService<ITargetAvailabilityService>(),
            sp.GetService<ITargetExecutionTracker>(),
            sp.GetService<IFleetHardwareService>(),
            sp.GetRequiredService<ILogger<ModelPreloadService>>(),
            // Task #184 (SSD engram offloading): the recommendation store supplies the
            // per-(target, model) mmap flag for the preload generate body (nullable — minimal
            // test hosts without the store keep working; fail-open when absent).
            sp.GetService<IRecommendationStore>()));

        // Model pull (task #125): the dedicated "ModelPull" client carries NO client-level
        // timeout (pulls are legitimately long; per-request CTS budgets apply — same shape as
        // the "Benchmark" client) with the codebase-standard 10 s PooledConnectionLifetime.
        // The service resolves the target LIVE from IOptionsMonitor (runtime-added targets
        // work), drives the daemon's /api/pull (streaming) + /api/create (context alias) and
        // best-effort refreshes the target catalog on success. All dependencies except the
        // options monitor + client + logger are nullable-tolerant (minimal test hosts keep
        // working, like the rest of the graph).
        services.AddHttpClient("ModelPull", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        })
        .ConfigurePrimaryHttpMessageHandler(_ =>
        {
            return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) };
        });
        services.AddSingleton<IModelPullService>(sp => new ModelPullService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetService<IModelCatalogCacheService>(),
            sp.GetService<ITargetLivenessService>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("ModelPull"),
            sp.GetRequiredService<ILogger<ModelPullService>>()));

        // Model uninstall (task #126, report item #7): the destructive counterpart of the
        // model pre-load — validates the fleet model + target roster BEFORE any daemon call,
        // then issues ONE fail-soft DELETE {target}/api/delete per selected target (request
        // order) via the 4 s catalog client. All enrichment dependencies are
        // nullable-tolerant so minimal test hosts keep working (defensive, like every other
        // endpoint in this graph).
        services.AddSingleton<IModelUninstallService>(sp => new ModelUninstallService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IOllamaModelCatalogClient>(),
            sp.GetService<IModelCatalogCacheService>(),
            sp.GetService<IFleetAggregationService>(),
            sp.GetService<ITargetAvailabilityService>(),
            sp.GetRequiredService<ILogger<ModelUninstallService>>()));

        // Externalized candidate model catalog (remote-first with AppData cache / air-gapped
        // override and embedded fallback): Startup loads synchronously from AppData or embedded;
        // the hosted background service fetches the remote catalog non-blockingly and refreshes
        // periodically. Custom/test stateDirectory isolates models.json inside effectiveStateDirectory.
        var defaultProductionStateDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OllamaRouter",
            "state");
        var defaultCatalogFilePath = !string.IsNullOrWhiteSpace(stateDirectory) ||
            !string.Equals(effectiveStateDirectory, defaultProductionStateDir, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(effectiveStateDirectory, "models.json")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OllamaRouter",
                "models.json");

        services.AddHttpClient("ModelCatalog", client =>
        {
            // Per-request timeout is enforced live via ModelCatalogOptions.HttpTimeoutSeconds
            // inside CandidateModelCatalogService so runtime config reloads take effect immediately.
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        })
        .ConfigurePrimaryHttpMessageHandler(_ => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) });

        services.AddSingleton<CandidateModelCatalogService>(sp => new CandidateModelCatalogService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("ModelCatalog"),
            sp.GetRequiredService<ILogger<CandidateModelCatalogService>>(),
            defaultCatalogFilePath));
        services.AddSingleton<ICandidateModelCatalogProvider>(sp => sp.GetRequiredService<CandidateModelCatalogService>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<CandidateModelCatalogService>());
        services.AddSingleton<IOptions<CandidateModelCatalogOptions>>(sp =>
            new LiveCandidateModelCatalogOptions(sp.GetRequiredService<ICandidateModelCatalogProvider>()));

        // Micro-benchmark engine (task #28): the "Benchmark" client carries no
        // client-level timeout (pulls are legitimately long; per-request CTS budgets apply)
        // and the runner persists <state>/benchmarks.json + <state>/targets-speed.json next
        // to targets-hardware.json (machine-generated state, never config/).
        services.AddHttpClient("Benchmark", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        })
        .ConfigurePrimaryHttpMessageHandler(_ =>
        {
            return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromSeconds(10) };
        });
        services.AddSingleton<IMicroBenchmarkRunner>(sp => new MicroBenchmarkRunner(
            sp.GetRequiredService<IOptions<CandidateModelCatalogOptions>>(),
            sp.GetRequiredService<IFleetHardwareService>(),
            sp.GetRequiredService<ITokenEstimator>(),
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IOllamaModelCatalogClient>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("Benchmark"),
            // Optional: test hosts without a full application host fall back to a token that
            // is never cancelled (cancellation is an optimization, not a contract).
            sp.GetService<IHostApplicationLifetime>() ?? NullHostApplicationLifetime.Instance,
            sp.GetRequiredService<ILogger<MicroBenchmarkRunner>>(),
            Path.Combine(effectiveStateDirectory, "benchmarks.json"),
            Path.Combine(effectiveStateDirectory, "targets-speed.json")));
        services.AddSingleton<IActivityMonitorService, ActivityMonitorService>();
        services.AddSingleton<IInferenceRequestRecorder, InferenceRequestRecorder>();
        services.AddSingleton<ITokenMetricsRecorder, TokenMetricsRecorder>();
        // Bounded per-session usage aggregates (task #85, persisted task #105): best-effort
        // persisted to <state>/session-usage.json (raw counters only, LRU order) with throttled
        // ~30 s background saves + a graceful-shutdown flush (mirrors IActivityStatisticsService);
        // the live cap is read from IOptionsMonitor inside the store on every Record
        // (OllamaRouter:SessionUsageMaxSessions).
        services.AddSingleton<ISessionUsageStore>(sp => new SessionUsageStore(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<SessionUsageStore>(),
            Path.Combine(effectiveStateDirectory, "session-usage.json"),
            sp.GetService<IHostApplicationLifetime>() ?? NullHostApplicationLifetime.Instance));
        // Best-effort local client process identity resolver (task #106): maps an untagged
        // loopback caller's source TCP port to the owning local process name for monitoring /
        // usage attribution (display-only — never fed to sticky KV-cache routing or the session
        // response echo). Singleton: the bounded 30 s per-source-port cache is shared across all
        // requests so HTTP keep-alive traffic resolves with zero repeated OS syscalls; the
        // parameterless constructor wires the platform implementation (NativeAOT-safe).
        services.AddSingleton<ILocalClientIdentityResolver, LocalClientIdentityResolver>();

        // OpenAI-compatible dispatch client factory (task #60): pooled per (base address, API key)
        // with the codebase-standard 10 s PooledConnectionLifetime handlers and infinite client
        // timeouts. Deterministically owned by the factory (no AddHttpClient registration — named
        // clients would double-manage the same handler/client lifecycle). Task #61 resolves its
        // per-target IChatClient from this singleton.
        services.AddSingleton<IOpenAiChatClientFactory, OpenAiChatClientFactory>();

        // Task #61 dual-path dispatch engine: the Ollama IChatClient factory (pooled per base
        // address, mirror image of the OpenAI factory above), the two stateless inbound request
        // parsers (task #59) and the target-name → IChatClient resolver that owns the pooled
        // factory reconciliation (its IOptionsMonitor change-callback lives here, not in the
        // middleware).
        services.AddSingleton<IOllamaChatClientFactory, OllamaChatClientFactory>();
        services.AddSingleton<OllamaChatRequestParser>();
        services.AddSingleton<OpenAIChatRequestParser>();
        services.AddSingleton<ITargetChatClientProvider>(sp => new TargetChatClientProvider(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IOpenAiChatClientFactory>(),
            sp.GetRequiredService<IOllamaChatClientFactory>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<TargetChatClientProvider>()));
        services.AddSingleton<IActivityStatisticsService>(sp =>
            new ActivityStatisticsService(
                Path.Combine(effectiveStateDirectory, "activity-statistics.json"),
                sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<ILogger<ActivityStatisticsService>>()));
        // Durable per-agent daily statistics (task #179): the same success-only counting
        // semantics as IActivityStatisticsService, additionally keyed by the request's agent
        // identity (X-OllamaRouter-Agent-Id / the process:<Name> local fallback). Best-effort
        // persisted to <state>/agent-statistics.json (RAW counters only — cost figures are
        // computed at read time) with throttled ~30 s background saves + a graceful-shutdown
        // flush (the SessionUsageStore atomic temp-file write variant; in-memory only in
        // tests without a state file path). Singleton: the read models (snapshot / window
        // totals) are fast in-memory reads also consumed by the future budget-enforcement
        // middleware (no disk I/O).
        services.AddSingleton<IAgentStatisticsService>(sp => new AgentStatisticsService(
            Path.Combine(effectiveStateDirectory, "agent-statistics.json"),
            sp.GetService<IHostApplicationLifetime>() ?? NullHostApplicationLifetime.Instance,
            sp.GetRequiredService<ILogger<AgentStatisticsService>>()));
        // Per-agent Virtual Wallet domain (task #197): evaluates the agent's paid-cloud spend
        // (success-only agent statistics × IModelPricingService, gated by the shared
        // IsPaidCloudTarget rule) against the LIVE OllamaRouter:Wallets policies (cumulative
        // global cap + rolling temporal cap), exposes the durable operator adjustments/resets
        // (<state>/wallets.json — atomic, fail-open; policies stay in config, adjustments in
        // state) and an in-flight reservation ledger so parallel pre-flight estimates cannot
        // overdraft a remaining cap. Registered after IModelPricingService (~L330) and
        // IAgentStatisticsService above — dependency order satisfied, no cycles.
        services.AddSingleton<IAgentWalletService>(sp => new AgentWalletService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IModelPricingService>(),
            sp.GetRequiredService<IAgentStatisticsService>(),
            Path.Combine(effectiveStateDirectory, "wallets.json"),
            sp.GetService<IHostApplicationLifetime>() ?? NullHostApplicationLifetime.Instance,
            sp.GetRequiredService<ILogger<AgentWalletService>>()));
        services.AddSingleton<ITargetAvailabilityService>(sp =>
            new TargetAvailabilityService(
                Path.Combine(effectiveStateDirectory, "targets.json"),
                sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
                sp.GetRequiredService<ILogger<TargetAvailabilityService>>()));

        // Native role recommendations + node context ceilings (task #66): the stateless
        // engine (pure algorithm) and the live matrix store over
        // <state>/recommended.json (machine-generated state, never config/ — same
        // convention as benchmarks.json / targets-hardware.json). The store auto-loads the
        // file fail-soft at startup so the ceilings survive router restarts.
        services.AddSingleton<IRecommendationEngine, RecommendationEngine>();
        services.AddSingleton<IRecommendationStore>(sp => new RecommendationStore(
            Path.Combine(effectiveStateDirectory, "recommended.json"),
            sp.GetService<ILoggerFactory>()?.CreateLogger<RecommendationStore>()));

        // Target liveness prober (singleton + hosted service): boot probe + background re-prober.
        // The IHostedService registration uses a DIRECT factory (not AddHostedService(sp => ...))
        // because the factory-form overload trips a .NET 10 TryAddEnumerable type-validation
        // ("indistinguishable from other services registered for IHostedService"); the direct
        // registration is behavior-identical (IHostedService is an IEnumerable aggregate resolved
        // by the host the same way) and works in both the production host and the test host.
        services.AddSingleton<ITargetLivenessService>(sp => new TargetLivenessService(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<IModelCatalogCacheService>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("LivenessProbe"),
            sp.GetRequiredService<ILogger<TargetLivenessService>>(),
            reprobeInterval,
            onlineCacheTtl,
            // Task #94: liveness-recovery streak reconciliation (defensive GetService, consistent
            // with the graph's minimal-host tolerance; the streak singleton is registered earlier
            // in this core, so it always resolves in production).
            sp.GetService<ITargetFailureStreakService>(),
            sp.GetService<IContextAutoShrinkManager>(),
            sp.GetService<ISessionAffinityService>()));
        services.AddSingleton<IHostedService>(sp => (IHostedService)sp.GetRequiredService<ITargetLivenessService>());

        // Multi-target execution state tracker (singleton + hosted refresh timer). The SP factory injects
        // the shared Auto-Shrink Manager so evicted models reset their leases.
        services.AddSingleton<ITargetExecutionTracker>(sp => new TargetExecutionTracker(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp.GetRequiredService<ITargetLivenessService>(),
            sp.GetRequiredService<ITargetAvailabilityService>(),
            sp.GetRequiredService<IOllamaModelCatalogClient>(),
            sp.GetRequiredService<ILogger<TargetExecutionTracker>>(),
            contextShrinkManager: sp.GetRequiredService<IContextAutoShrinkManager>()));
        services.AddHostedService<TargetExecutionTrackerRefreshService>();

        return services;
    }

    /// <summary>
    /// Applies the OllamaRouter request pipeline in the exact production order: the API key
    /// auth middleware FIRST (a 401 short-circuits before everything else; path-based
    /// protection of the config-affecting route set, or of EVERY route when
    /// <c>ApiSecurity.RequireKeyForAllEndpoints</c> is set), then the routing middleware
    /// (before <c>UseRouting</c> so the X-Ollama-Target header is set before route selection), then the
    /// hybrid short-circuit endpoints, the monitor endpoints, and finally the YARP catch-all.
    /// </summary>
    public static WebApplication UseOllamaRouterPipeline(this WebApplication app)
    {
        // 0. API KEY AUTH (task #50): must run FIRST so a 401 short-circuits before header
        //    sanitization/dispatch, endpoint selection and the YARP proxy.
        app.UseMiddleware<ApiKeyAuthMiddleware>();

        // 1. INSPECTION MIDDLEWARE (dynamic routing). Must run before UseRouting: because
        //    WebApplication implicitly inserts UseRouting at the very beginning as soon as any Map*
        //    is called, UseRouting() must be called explicitly here, after the middleware, so the
        //    header is set before route selection happens.
        app.UseMiddleware<OllamaRoutingMiddleware>();
        app.UseRouting();

        // 2. HYBRID ENDPOINTS /api/tags, /api/ps and /v1/models (short-circuit YARP).
        app.MapOllamaRouterEndpoints();

        // 2b. PROGRAMMATIC ROUTER API /api/router/info + /api/router/fleet (lightweight
        //     identity / fleet hardware topology endpoints for external tooling).
        app.MapOllamaRouterApiEndpoints();

        // 2c. RUNTIME OPENAPI DOCUMENT (task #51): the /api/router/ management API description,
        //     generated per request from the endpoint metadata + the source-generated DTO
        //     schemas (always in sync; AOT-safe). Mapped unconditionally (ALL environments —
        //     not Development-gated). The {documentName} route parameter keeps the pattern
        //     single-segment (other *.json names 404) and the route intersects no existing
        //     endpoint (the models/{*...} catch-alls live under the /models/ prefix).
        app.MapOpenApi(RouterOpenApiConventions.DocumentRoute);

        // Lightweight activity monitoring UI (no VRAM impact, in-memory state only).
        app.MapOllamaMonitorEndpoints();

        // 3. YARP CATCH-ALL.
        app.MapReverseProxy();

        return app;
    }

    /// <summary>
    /// Resolves the configured fleet targets plus the Cloud pseudo-target (deduplicated,
    /// case-insensitively). Invalid <c>Targets</c> entries are skipped with a warning.
    /// </summary>
    public static IReadOnlyList<RoutingTarget> BuildFleetTargets(OllamaRouterOptions options, ILogger? logger = null)
    {
        var targets = options.GetEffectiveTargets(logger)
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => (RoutingTarget)t.Name!)
            .DistinctBy(t => t.Value ?? "", StringComparer.OrdinalIgnoreCase);

        var list = targets.ToList();
        if (!list.Any(t => t == RoutingTarget.Cloud))
        {
            list.Add(RoutingTarget.Cloud);
        }

        return list;
    }

    /// <summary>
    /// Fallback <see cref="IHostApplicationLifetime"/> for bare ServiceCollection hosts (tests)
    /// that have no application host: the stopping token is never cancelled, which is a
    /// safe degradation (benchmark-run cancellation is an optimization, not a contract).
    /// </summary>
    private sealed class NullHostApplicationLifetime : IHostApplicationLifetime
    {
        public static readonly NullHostApplicationLifetime Instance = new();

        public CancellationToken ApplicationStarted { get; } = CancellationToken.None;

        public CancellationToken ApplicationStopping { get; } = CancellationToken.None;

        public CancellationToken ApplicationStopped { get; } = CancellationToken.None;

        public void StopApplication() { }
    }
}
