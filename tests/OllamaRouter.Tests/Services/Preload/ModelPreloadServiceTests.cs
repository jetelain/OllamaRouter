using OllamaRouter.Tests.TestHelpers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OllamaRouter.Endpoints;
using OllamaRouter.Options;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Preload;
using OllamaRouter.Services.Recommendations;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Services.Preload;

/// <summary>
/// Selection + execution matrix for the router-owned model pre-load service (task #44): the
/// ordered safety gates (routable -> catalog presence -> discoverable capability -> hardware ->
/// context ceiling), the ranking keys (idle-first busy bypass, server-class preference for
/// large intents, least-busy, declaration order), the keep-alive class defaults, the fail-soft
/// load/confirmation, and the side-effect-free preview.
/// </summary>
public class ModelPreloadServiceTests
{
    private const string DesktopUrl = "http://127.0.0.1:11435";
    private const string ServerUrl = "http://192.168.1.10:11434";
    private const string LaptopUrl = "http://192.168.1.20:11435";
    private const string Model = "llama3:8b";
    private const long Dense8B = 8_000_000_000L;

    private sealed record Fleet(
        ModelPreloadService Sut,
        Mock<IOllamaModelCatalogClient> Catalog,
        OllamaRouterOptions Options);

    private static OllamaTargetOptions Target(string name, string url, int? vramMb) => new()
    {
        Name = name,
        Url = url,
        MaxVramMB = vramMb
    };

    private static JsonArray TagsBody(params (string Name, long Size)[] models)
    {
        var arr = new JsonArray();
        foreach (var (name, size) in models)
        {
            arr.Add(new JsonObject { ["name"] = name, ["model"] = name, ["size"] = size });
        }

        return arr;
    }

    private static JsonObject DenseShow(long parameterCount, int? numCtx = null)
    {
        var obj = new JsonObject
        {
            ["model_info"] = new JsonObject { ["general.parameter_count"] = parameterCount },
            ["details"] = new JsonObject { ["family"] = "llama" }
        };

        if (numCtx is { } value)
        {
            obj["modelfile"] = $"# Modelfile\nPARAMETER num_ctx {value}\n";
        }

        return obj;
    }

    /// <summary>
    /// A MoE <c>/api/show</c> fixture (task #187): <c>*.expert_count &gt; 0</c> classifies the
    /// model as MoE via <c>ClassifyArchitecture</c> (CPU-offload-capable → no hardware veto on
    /// small targets), <c>*.context_length</c> is the native GGUF context limit, and the
    /// Modelfile text pins <c>num_ctx</c> (same parser shape as <see cref="DenseShow"/>).
    /// </summary>
    private static JsonObject MoeShow(long parameterCount, int numCtx, long nativeContextLength, int expertCount = 256, string family = "qwen4moe") => new()
    {
        ["model_info"] = new JsonObject
        {
            ["general.parameter_count"] = parameterCount,
            [$"{family}.expert_count"] = expertCount,
            [$"{family}.context_length"] = nativeContextLength
        },
        ["details"] = new JsonObject { ["family"] = family },
        ["modelfile"] = $"# Modelfile\nPARAMETER num_ctx {numCtx}\n"
    };

    /// <summary>
    /// Records what the service passed to the bounded load call — the wire-level observation
    /// point of the num_ctx preserve/expansion policy (task #187): <c>NumCtx == null</c> means
    /// <c>options.num_ctx</c> was OMITTED from <c>POST /api/generate</c> (node default kept).
    /// </summary>
    private sealed class LoadCapture
    {
        public bool Called { get; set; }
        public string? Url { get; set; }
        public string? Model { get; set; }
        public int? KeepAlive { get; set; }
        public int? NumCtx { get; set; }
        /// <summary>Task #184: the useMmap argument the service passed (null when no mmap profile).</summary>
        public bool? UseMmap { get; set; }
    }

    /// <summary>
    /// Scripts the load + <c>/api/ps</c> residency paths on the strict mock (mirroring
    /// <c>PreloadAsync_IssuesLoadAndConfirmsResidency</c>) and captures the call arguments.
    /// </summary>
    private static LoadCapture ScriptPreloadLoad(Fleet fleet, string runningModelsUrl, string modelName)
    {
        var capture = new LoadCapture();
        fleet.Catalog
            .Setup(c => c.PreloadModelAsync(
                It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<string?, string, int, int?, bool?, CancellationToken>((url, model, keepAlive, numCtx, useMmap, _) =>
            {
                capture.Called = true;
                capture.Url = url;
                capture.Model = model;
                capture.KeepAlive = keepAlive;
                capture.NumCtx = numCtx;
                capture.UseMmap = useMmap;
            })
            .ReturnsAsync(new PreloadOutcome(true));
        fleet.Catalog
            .Setup(c => c.GetRunningModelNamesAsync(runningModelsUrl, It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { modelName }));
        return capture;
    }

    private static TargetExecutionState State(RoutingTarget target, int inFlight, params string[] loaded) =>
        new(target, inFlight, loaded.Select(n => new TargetLoadedModel(n, 1_000_000)).ToList(), 0, DateTimeOffset.UtcNow, false);

    /// <summary>
    /// Builds the real service on top of a strict-mocked catalog client: the catalog presence
    /// path (GetTagsWithDigestAsync) and the capability path (GetShowAsync) are scripted per
    /// target, liveness/availability/tracker are scripted from dictionaries (all online/enabled
    /// by default), and the real ModelCatalogCacheService + ModelCapabilityEngine run in between.
    /// </summary>
    private static Fleet CreateFleet(
        OllamaTargetOptions[] targets,
        Dictionary<string, (JsonArray Tags, IReadOnlyDictionary<string, JsonObject> Shows)> catalogs,
        IReadOnlyDictionary<RoutingTarget, TargetLivenessState>? livenessStates = null,
        IReadOnlyDictionary<RoutingTarget, TargetExecutionState>? executionStates = null,
        bool cloudEnabled = false,
        string? cloudDefaultModel = null,
        IRecommendationStore? recommendations = null,
        IReadOnlyDictionary<string, bool>? availabilityFlags = null)
    {
        var options = new OllamaRouterOptions
        {
            Targets = targets,
            Models = new Dictionary<string, ModelThresholds>(),
            DynamicContext = new DynamicContextOptions { Enabled = true },
            CloudOverflow = { Enabled = cloudEnabled, DefaultModel = cloudDefaultModel }
        };

        var catalog = new Mock<IOllamaModelCatalogClient>(MockBehavior.Strict);
        foreach (var (url, (tags, shows)) in catalogs)
        {
            var digest = $"digest-{url}";
            catalog
                .Setup(c => c.GetTagsWithDigestAsync(url, It.IsAny<CancellationToken>()))
                .ReturnsAsync((tags, digest));
            catalog
                .Setup(c => c.GetShowAsync(url, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>((_, model, _) =>
                    Task.FromResult<JsonObject?>(shows.TryGetValue(model, out var show) ? show : null));
        }

        var states = livenessStates ?? new Dictionary<RoutingTarget, TargetLivenessState>();
        var liveness = new Mock<ITargetLivenessService>();
        liveness
            .Setup(l => l.IsOnline(It.IsAny<RoutingTarget>()))
            .Returns<RoutingTarget>(t => states.TryGetValue(t, out var s) ? s == TargetLivenessState.Online : true);
        liveness
            .SetupGet(l => l.ServiceStartTimeUtc)
            .Returns(DateTimeOffset.UtcNow.AddMinutes(1)); // outside the 10 s startup grace window

        var availability = new Mock<ITargetAvailabilityService>();
        availability
            .Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>()))
            // Task #215: per-target admin-availability override (default = all enabled, the
            // pre-existing posture); a false flag simulates the /monitor + targets.json toggle.
            .Returns<RoutingTarget>(t =>
                availabilityFlags is null || !availabilityFlags.TryGetValue(t.Value, out var enabled) || enabled);

        var tracker = new Mock<ITargetExecutionTracker>();
        tracker
            .Setup(t => t.GetState(It.IsAny<RoutingTarget>()))
            .Returns<RoutingTarget>(t => executionStates?.GetValueOrDefault(t));

        var catalogCache = new ModelCatalogCacheService(catalog.Object, new MemoryCache(new MemoryCacheOptions()));
        var engine = new ModelCapabilityEngine(
            catalog.Object,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ModelCapabilityEngine>.Instance,
            catalogCache);

        var sut = new ModelPreloadService(
            new TestOptionsMonitor<OllamaRouterOptions>(options),
            catalog.Object,
            catalogCache,
            engine,
            liveness.Object,
            availability.Object,
            tracker.Object,
            null,
            NullLogger<ModelPreloadService>.Instance,
            recommendations);

        return new Fleet(sut, catalog, options);
    }

    /// <summary>Two-target fleet: Desktop (16 GB) declared first + Server (96 GB), both hosting the 8B model.</summary>
    private static Fleet DesktopThenServer(
        int? desktopNumCtx = null,
        int? serverNumCtx = null,
        IReadOnlyDictionary<RoutingTarget, TargetExecutionState>? executionStates = null,
        string model = Model,
        long parameters = Dense8B,
        IReadOnlyDictionary<RoutingTarget, TargetLivenessState>? livenessStates = null,
        IRecommendationStore? recommendations = null,
        IReadOnlyDictionary<string, bool>? availabilityFlags = null)
    {
        OllamaTargetOptions[] targets =
        [
            Target("Desktop", DesktopUrl, 16_384),
            Target("Server", ServerUrl, 98_304)
        ];
        var catalogs = new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
        {
            [DesktopUrl] = (TagsBody((model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [model] = DenseShow(parameters, desktopNumCtx) }),
            [ServerUrl] = (TagsBody((model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [model] = DenseShow(parameters, serverNumCtx) })
        };
        return CreateFleet(targets, catalogs, livenessStates, executionStates, recommendations: recommendations, availabilityFlags: availabilityFlags);
    }

    /// <summary>
    /// Task #184: a fail-soft <see cref="RecommendationStore"/> pre-activated with a models-only
    /// matrix carrying the per-(target, model) UseMmap flag (the preload injection lookup reads
    /// <c>Models</c> via TryGetNodeUseMmap).
    /// </summary>
    private static RecommendationStore UseMmapStore(params (string Model, string Target, bool UseMmap)[] nodes)
    {
        var store = new RecommendationStore(Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}.json"));
        var models = new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (model, target, useMmap) in nodes)
        {
            var node = new NodeRoleProfile(target, 131_072, null, 30.0, null, UseMmap: useMmap);
            if (models.TryGetValue(model, out var existing))
            {
                models[model] = existing with { Nodes = [.. existing.Nodes, node] };
            }
            else
            {
                models[model] = new ModelNodeProfile(model, "Dense", 131_072, "q4", [node]);
            }
        }

        store.Activate(new FleetRecommendations(
            DateTimeOffset.UtcNow,
            new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase),
            models));
        return store;
    }

    /// <summary>
    /// Task #215: a fail-soft <see cref="RecommendationStore"/> pre-activated with virtual role
    /// aliases and/or per-(target, model) benchmark-verified context ceilings — the two lookup
    /// surfaces the preload path consumes (GetRole translation + TryGetNodeContextCeiling clamp).
    /// </summary>
    private static RecommendationStore ActiveStore(
        IReadOnlyDictionary<string, string>? roles = null,
        params (string Model, string Target, int Ceiling)[] ceilings)
    {
        var store = new RecommendationStore(Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}.json"));
        var roleRecs = new Dictionary<string, RoleRecommendation>(StringComparer.OrdinalIgnoreCase);
        if (roles is not null)
        {
            foreach (var (alias, model) in roles)
            {
                roleRecs[alias] = new RoleRecommendation(alias, model, 131_072, "test role", []);
            }
        }

        var models = new Dictionary<string, ModelNodeProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (model, target, ceiling) in ceilings)
        {
            var node = new NodeRoleProfile(target, ceiling, null, 30.0, null);
            if (models.TryGetValue(model, out var existing))
            {
                models[model] = existing with { Nodes = [.. existing.Nodes, node] };
            }
            else
            {
                models[model] = new ModelNodeProfile(model, "Dense", 131_072, "q4", [node]);
            }
        }

        store.Activate(new FleetRecommendations(
            DateTimeOffset.UtcNow,
            roleRecs,
            models));
        return store;
    }

    // ------------------------------------------------------------------
    //  Context-intent gate + server-class preference (AC5)
    // ------------------------------------------------------------------

    [Fact]
    public async Task LargeContextIntent_SelectsServerOverIdleDesktopWithSmallerCeiling()
    {
        // Desktop ceiling = 128k fallback < 260k + margin -> skipped; Server ceiling = 270k.
        var fleet = DesktopThenServer(serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, null, 260_000, null);

        Assert.NotNull(result);
        Assert.Equal("Server", result!.SelectedTarget);
        Assert.Equal(260_000, result.ContextIntentTokens);
        var desktop = result.Candidates.First(c => c.Target == "Desktop");
        Assert.False(desktop.Eligible);
        Assert.Equal("context ceiling 131072 below intent 260000", desktop.SkipReason);
        var server = result.Candidates.First(c => c.Target == "Server");
        Assert.True(server.Eligible);
        Assert.True(server.ServerClass);
        Assert.False(desktop.ServerClass);
    }

    [Fact]
    public async Task LargeContextIntent_AllCeilingsEqual_ServerClassPreferredWhenBothIdle()
    {
        // Both idle, both 270k ceilings, Desktop declared first -> the large-intent
        // server-class key still wins.
        var fleet = DesktopThenServer(desktopNumCtx: 270_000, serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, null, 260_000, null);

        Assert.Equal("Server", result!.SelectedTarget);
    }

    [Fact]
    public async Task NoExplicitIntent_UsesRecommendedWindowSoftFallback()
    {
        // Recommended = max ceiling (270k); the 128k Desktop then fails the soft gate
        // (upper-bound preference), the Server is selected. A soft intent NEVER forces
        // options.num_ctx: the node's default context is preserved (task #187).
        var fleet = DesktopThenServer(serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, null, null, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.Equal(270_000, result.ContextIntentTokens);
        Assert.Null(result.AppliedNumCtx); // soft intent: node default preserved
        Assert.False(result.Candidates.First(c => c.Target == "Desktop").Eligible);
    }

    // ------------------------------------------------------------------
    //  num_ctx preserve / expansion policy (task #187)
    // ------------------------------------------------------------------

    /// <summary>Single-target fleet hosting one MoE model (production Qwen4-35B-A3B shape).</summary>
    private static Fleet MoeFleet(int modelfileNumCtx, long nativeContextLength, string model = "qwen4:35b-a3b") =>
        CreateFleet(
            [Target("Server", ServerUrl, 98_304)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [ServerUrl] = (TagsBody((model, 20_000_000_000L)),
                    new Dictionary<string, JsonObject> { [model] = MoeShow(35_000_000_000L, modelfileNumCtx, nativeContextLength) })
            });

    [Fact]
    public async Task ExplicitIntentBelowModelfileDefault_PreservesNodeDefaultAndOmitsNumCtx()
    {
        // Production Qwen4-35B-A3B shape: Modelfile pin 262,144 + native 1,048,576 -> the MoE
        // extensible ceiling is 1,048,576. An explicit warm-up intent of 49,152 (Ideation
        // session warmup) must NOT force options.num_ctx: the daemon keeps its 262,144 default
        // instead of evicting/reloading the resident runner ("runner options changed").
        const string MoeModel = "qwen4:35b-a3b";
        var fleet = MoeFleet(262_144, 1_048_576, MoeModel);
        var capture = ScriptPreloadLoad(fleet, ServerUrl, MoeModel);

        var result = await fleet.Sut.PreloadAsync(MoeModel, null, 49_152, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Null(result.AppliedNumCtx); // node default (262,144) covers the intent
        Assert.Equal(49_152, result.ContextIntentTokens); // the explicit intent still reports
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx); // options.num_ctx OMITTED from POST /api/generate
    }

    [Fact]
    public async Task SoftIntent_UsesAliasNumCtxInsteadOf1MNative_AndPreservesNodeDefault()
    {
        // Parameterless preload (soft intent): recommendedContextWindow uses the alias's
        // configured Modelfile num_ctx (262,144), NOT the raw 1M GGUF native context length,
        // and never forces options.num_ctx.
        const string MoeModel = "qwen4:35b-a3b";
        var fleet = MoeFleet(262_144, 1_048_576, MoeModel);
        var capture = ScriptPreloadLoad(fleet, ServerUrl, MoeModel);

        var result = await fleet.Sut.PreloadAsync(MoeModel, null, null, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Null(result.AppliedNumCtx); // soft intent: never force
        Assert.Equal(262_144, result.ContextIntentTokens); // matches recommendedContextWindow (alias num_ctx)
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx);
    }

    [Fact]
    public async Task SoftIntent_NeverForcesNumCtx_WhenFleetRecommendedExceedsSelectedNodeDefault()
    {
        // Task #187 invariant: even when the fleet's recommendedContextWindow (262,144 from the
        // busy Server) exceeds the selected idle Desktop node's Modelfile default (131,072), a
        // parameterless soft intent must NOT force options.num_ctx (node default preserved).
        const string MoeModel = "qwen4:35b-a3b";
        var fleet = CreateFleet(
            [Target("Desktop", DesktopUrl, 16_384), Target("Server", ServerUrl, 98_304)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [DesktopUrl] = (TagsBody((MoeModel, 20_000_000_000L)),
                    new Dictionary<string, JsonObject> { [MoeModel] = MoeShow(35_000_000_000L, 131_072, 1_048_576) }),
                [ServerUrl] = (TagsBody((MoeModel, 20_000_000_000L)),
                    new Dictionary<string, JsonObject> { [MoeModel] = MoeShow(35_000_000_000L, 262_144, 1_048_576) })
            },
            executionStates: new Dictionary<RoutingTarget, TargetExecutionState>
            {
                [(RoutingTarget)"Server"] = State((RoutingTarget)"Server", inFlight: 1),
                [(RoutingTarget)"Desktop"] = State((RoutingTarget)"Desktop", inFlight: 0)
            });
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, MoeModel);

        var result = await fleet.Sut.PreloadAsync(MoeModel, null, null, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Null(result.AppliedNumCtx); // soft intent: never force
        Assert.Equal(262_144, result.ContextIntentTokens); // fleet recommended (Server 262k) > Desktop default (131k)
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx);
    }

    [Fact]
    public async Task SoftIntent_MoeWithModelfilePin4096AboveSmallerNative_SucceedsAndPreservesNodeDefault()
    {
        const string MoeModel = "tiny-moe:latest";
        var fleet = MoeFleet(modelfileNumCtx: 4_096, nativeContextLength: 2_048, model: MoeModel);
        var capture = ScriptPreloadLoad(fleet, ServerUrl, MoeModel);

        var result = await fleet.Sut.PreloadAsync(MoeModel, null, null, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Equal(4_096, result.ContextIntentTokens);
        Assert.Null(result.AppliedNumCtx);
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx);
    }

    [Fact]
    public async Task SoftIntent_DenseWithSub4096ModelfileNumCtx_Uses2048IntentAndSucceeds()
    {
        var fleet = DesktopThenServer(desktopNumCtx: 2_048, serverNumCtx: 2_048);
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, null, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Equal(2_048, result.ContextIntentTokens);
        Assert.Null(result.AppliedNumCtx);
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx);
    }

    [Fact]
    public async Task SoftIntent_MoeWithMaxContextTokensOverride_CapsBelowPinAndNeverInflatesAbovePin()
    {
        const string MoeModel = "qwen4:35b-a3b";

        // Case 1: MaxContextTokens (200k) < Modelfile pin (262k) → soft intent capped to 200k
        var cappedFleet = MoeFleet(262_144, 1_048_576, MoeModel);
        cappedFleet.Options.Models["qwen4"] = new() { MaxContextTokens = 200_000 };
        var cappedResult = await cappedFleet.Sut.PreviewAsync(MoeModel, null, null, null);
        Assert.Equal("Server", cappedResult!.SelectedTarget);
        Assert.Equal(200_000, cappedResult.ContextIntentTokens);
        Assert.Null(cappedResult.AppliedNumCtx);

        // Case 2: MaxContextTokens (500k) > Modelfile pin (262k) → soft intent stays at 262k,
        // while explicit request intent (400k) can still expand up to MaxContextTokens (500k).
        var raisedFleet = MoeFleet(262_144, 1_048_576, MoeModel);
        raisedFleet.Options.Models["qwen4"] = new() { MaxContextTokens = 500_000 };
        var softResult = await raisedFleet.Sut.PreviewAsync(MoeModel, null, null, null);
        Assert.Equal("Server", softResult!.SelectedTarget);
        Assert.Equal(262_144, softResult.ContextIntentTokens);
        Assert.Null(softResult.AppliedNumCtx);

        var explicitResult = await raisedFleet.Sut.PreviewAsync(MoeModel, null, 400_000, null);
        Assert.Equal("Server", explicitResult!.SelectedTarget);
        Assert.Equal(400_000, explicitResult.AppliedNumCtx);
    }

    [Fact]
    public async Task ExplicitIntentAboveModelfileDefault_PinsMinIntentCeiling()
    {
        // Expansion: 500,000 exceeds the node's 262,144 default (and fits the 1,048,576
        // extensible ceiling) -> options.num_ctx = min(intent, ceiling) = 500,000.
        const string MoeModel = "qwen4:35b-a3b";
        var fleet = MoeFleet(262_144, 1_048_576, MoeModel);
        var capture = ScriptPreloadLoad(fleet, ServerUrl, MoeModel);

        var result = await fleet.Sut.PreloadAsync(MoeModel, null, 500_000, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Equal(500_000, result.AppliedNumCtx);
        Assert.True(capture.Called);
        Assert.Equal(500_000, capture.NumCtx);
    }

    [Fact]
    public async Task ExplicitIntentBelowOllamaDefault_OnUnpinnedModel_PreservesDaemonDefault()
    {
        // Shrink guard: an UNPINNED model still runs at the daemon's Ollama 4096 default
        // (the CDefault rule), so an explicit intent of 2,048 must also be preserved —
        // forcing num_ctx = 2048 would shrink/evict a resident default-context runner.
        var fleet = DesktopThenServer();
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, 2_048, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.Null(result.AppliedNumCtx); // effective default 4096 >= intent 2048
        Assert.Equal(2_048, result.ContextIntentTokens);
        Assert.True(capture.Called);
        Assert.Null(capture.NumCtx);
    }

    [Fact]
    public async Task ExplicitIntentAboveMoeExtensibleCeiling_StillRejected()
    {
        // Eligibility gating is UNCHANGED by the policy: pin 262,144 + native 262,144 ->
        // ceiling 262,144; a 270,000 intent is still skipped (no expansion past the ceiling).
        const string MoeModel = "qwen4:35b-a3b";
        var fleet = MoeFleet(262_144, 262_144, MoeModel);

        var result = await fleet.Sut.PreviewAsync(MoeModel, null, 270_000, null);

        Assert.NotNull(result);
        Assert.Null(result!.SelectedTarget);
        Assert.Null(result.Error);
        Assert.Contains("no eligible target", result.Reason);
        var candidate = Assert.Single(result.Candidates);
        Assert.False(candidate.Eligible);
        Assert.Equal("context ceiling 262144 below intent 270000", candidate.SkipReason);
    }

    // ------------------------------------------------------------------
    //  Ranking: idle-first busy bypass, least-busy, declaration order (AC6)
    // ------------------------------------------------------------------

    [Fact]
    public async Task BusyServer_IsBypassedInFavorOfIdleDesktop()
    {
        // Server declared FIRST and capable, but 2 requests in flight; Desktop idle.
        var fleet = CreateFleet(
            [Target("Server", ServerUrl, 98_304), Target("Desktop", DesktopUrl, 16_384)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [ServerUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) }),
                [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) })
            },
            executionStates: new Dictionary<RoutingTarget, TargetExecutionState>
            {
                [(RoutingTarget)"Server"] = State((RoutingTarget)"Server", inFlight: 2),
                [(RoutingTarget)"Desktop"] = State((RoutingTarget)"Desktop", inFlight: 0)
            });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        var server = result.Candidates.First(c => c.Target == "Server");
        Assert.True(server.Eligible);
        Assert.True(server.Busy);
    }

    [Fact]
    public async Task BothBusy_SelectsLowestInFlight()
    {
        var fleet = CreateFleet(
            [Target("Server", ServerUrl, 98_304), Target("Desktop", DesktopUrl, 16_384)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [ServerUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) }),
                [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) })
            },
            executionStates: new Dictionary<RoutingTarget, TargetExecutionState>
            {
                [(RoutingTarget)"Server"] = State((RoutingTarget)"Server", inFlight: 1),
                [(RoutingTarget)"Desktop"] = State((RoutingTarget)"Desktop", inFlight: 3)
            });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        // Small intent (no server-class key): least in-flight wins despite declaration order.
        Assert.Equal("Server", result!.SelectedTarget);
    }

    [Fact]
    public async Task SmallIntent_AllIdle_DeclarationOrderWins()
    {
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
    }

    [Fact]
    public async Task Candidates_ListEveryTargetInDeclarationOrder()
    {
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal(["Desktop", "Server"], result!.Candidates.Select(c => c.Target).ToList());
    }

    // ------------------------------------------------------------------
    //  Ordered safety gates: routable -> present -> discoverable -> hardware (AC4)
    // ------------------------------------------------------------------

    [Fact]
    public async Task OfflineTarget_IsSkippedWithRoutableReason()
    {
        OllamaTargetOptions[] targets = [Target("Desktop", DesktopUrl, 16_384), Target("Laptop", LaptopUrl, 8_192)];
        var catalogs = new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
        {
            [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) }),
            [LaptopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) })
        };
        var fleet = CreateFleet(
            targets,
            catalogs,
            livenessStates: new Dictionary<RoutingTarget, TargetLivenessState>
            {
                [(RoutingTarget)"Desktop"] = TargetLivenessState.Online,
                [(RoutingTarget)"Laptop"] = TargetLivenessState.Offline
            });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Equal("not routable (disabled/offline)", result.Candidates.First(c => c.Target == "Laptop").SkipReason);
    }

    [Fact]
    public async Task ModelAbsentFromTargetCatalog_IsSkipped()
    {
        OllamaTargetOptions[] targets = [Target("Desktop", DesktopUrl, 16_384), Target("Laptop", LaptopUrl, 8_192)];
        var catalogs = new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
        {
            [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) }),
            // Laptop hosts a DIFFERENT model only.
            [LaptopUrl] = (TagsBody(("other:1b", 1_000_000_000L)), new Dictionary<string, JsonObject>())
        };
        var fleet = CreateFleet(targets, catalogs);

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Equal("model not present in target catalog", result.Candidates.First(c => c.Target == "Laptop").SkipReason);
    }

    [Fact]
    public async Task UndiscoverableCapability_IsSkipped()
    {
        // The Laptop catalog lists the model (presence gate passes) but reports an EMPTY
        // digest (no digest-keyed metadata to serve) -> the discoverability gate skips it.
        // Moq: the latest setup wins, so the digest override below replaces the default one.
        OllamaTargetOptions[] targets = [Target("Desktop", DesktopUrl, 16_384), Target("Laptop", LaptopUrl, 8_192)];
        var catalogs = new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
        {
            [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) }),
            [LaptopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject>())
        };
        var fleet = CreateFleet(targets, catalogs);
        fleet.Catalog
            .Setup(c => c.GetTagsWithDigestAsync(LaptopUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TagsBody((Model, 4_000_000_000L)), string.Empty));

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Equal("capability undiscoverable", result.Candidates.First(c => c.Target == "Laptop").SkipReason);
    }

    [Fact]
    public async Task LargeDenseOnSmallTarget_IsVetoedWithExactReason()
    {
        const string LargeModel = "qwen2.5-coder:32b";
        OllamaTargetOptions[] targets = [Target("Laptop", LaptopUrl, 8_192), Target("Desktop", DesktopUrl, 16_384)];
        var catalogs = new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
        {
            [LaptopUrl] = (TagsBody((LargeModel, 20_000_000_000L)), new Dictionary<string, JsonObject> { [LargeModel] = DenseShow(32_000_000_000L) }),
            [DesktopUrl] = (TagsBody((LargeModel, 20_000_000_000L)), new Dictionary<string, JsonObject> { [LargeModel] = DenseShow(32_000_000_000L) })
        };
        var fleet = CreateFleet(targets, catalogs);

        var result = await fleet.Sut.PreviewAsync(LargeModel, null, 8192, null);

        // 16 GB Desktop is above the 12 GB small-target line -> capable; 8 GB Laptop vetoed.
        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Equal(ModelCapabilityEngine.LargeDenseVetoReason, result.Candidates.First(c => c.Target == "Laptop").SkipReason);
    }

    [Fact]
    public async Task NoEligibleTarget_ReturnsNullSelectionWithSkipReasons()
    {
        var fleet = DesktopThenServer(); // both ceilings 128k fallback

        var result = await fleet.Sut.PreviewAsync(Model, null, 260_000, null);

        Assert.NotNull(result);
        Assert.Null(result!.SelectedTarget);
        Assert.Null(result.Error);
        Assert.Contains("no eligible target", result.Reason);
        Assert.All(result.Candidates, c => Assert.False(c.Eligible));
        Assert.All(result.Candidates, c => Assert.Equal("context ceiling 131072 below intent 260000", c.SkipReason));
    }

    [Fact]
    public async Task CloudSynthesisOnlyModel_ResolvesButNoFleetTargetHostsIt()
    {
        // Cloud overflow names resolve in the fleet listing, but the Cloud pseudo-target is
        // never a preload candidate -> 503 shape (no Error, no SelectedTarget, skip reasons).
        var fleet = CreateFleet(
            [Target("Desktop", DesktopUrl, 16_384)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [DesktopUrl] = (TagsBody((Model, 4_000_000_000L)), new Dictionary<string, JsonObject> { [Model] = DenseShow(Dense8B) })
            },
            cloudEnabled: true,
            cloudDefaultModel: "cloud-only:1b");

        var result = await fleet.Sut.PreviewAsync("cloud-only:1b", null, 8192, null);

        Assert.NotNull(result);
        Assert.Null(result!.Error);
        Assert.Null(result.SelectedTarget);
        Assert.Equal("model not present in target catalog", result.Candidates.Single().SkipReason);
    }

    // ------------------------------------------------------------------
    //  Pins + 404 shapes (AC3)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PinnedTarget_IsHonoredCaseInsensitively_OverSelection()
    {
        // Both ceilings equal at 270k + large intent would pick the Server; the pin wins.
        var fleet = DesktopThenServer(desktopNumCtx: 270_000, serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, null, 260_000, "desktop");

        Assert.Equal("Desktop", result!.SelectedTarget);
        // Pinning restricts the evaluation to the pinned target (single candidate row).
        Assert.Single(result.Candidates);
        Assert.Equal("Desktop", result.Candidates.Single().Target);
    }

    [Fact]
    public async Task PinnedUnknownTarget_ReturnsTargetNotFound()
    {
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, "bogus");

        Assert.Equal("target not found: bogus", result!.Error);
        Assert.Null(result.SelectedTarget);
    }

    [Fact]
    public async Task UnknownModel_ReturnsModelNotFound()
    {
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync("nonexistent:9b", null, 8192, null);

        Assert.Equal("model not found", result!.Error);
        Assert.Null(result.SelectedTarget);
        Assert.Empty(result.Candidates);
    }

    // ------------------------------------------------------------------
    //  Keep-alive defaults + execution (AC9, AC10)
    // ------------------------------------------------------------------

    [Fact]
    public async Task NoExplicitKeepAlive_DesktopClassResolvesTo15Minutes()
    {
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Equal(900, result.AppliedKeepAliveSeconds);
    }

    [Fact]
    public async Task NoExplicitKeepAlive_ServerClassResolvesToIndefinite()
    {
        var fleet = DesktopThenServer(serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, null, 260_000, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.Equal(-1, result.AppliedKeepAliveSeconds);
    }

    [Fact]
    public async Task ExplicitKeepAlive_WinsVerbatimOverClassDefault()
    {
        var fleet = DesktopThenServer(serverNumCtx: 270_000);

        var result = await fleet.Sut.PreviewAsync(Model, 300, 260_000, null);

        Assert.Equal("Server", result!.SelectedTarget);
        Assert.Equal(300, result.AppliedKeepAliveSeconds);
    }

    [Fact]
    public async Task PreloadAsync_IssuesLoadAndConfirmsResidency()
    {
        var fleet = DesktopThenServer();
        int? calledKeepAlive = null;
        int? calledNumCtx = null;
        string? calledUrl = null;
        string? calledModel = null;
        fleet.Catalog
            .Setup(c => c.PreloadModelAsync(
                It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<string?, string, int, int?, bool?, CancellationToken>((url, model, keepAlive, numCtx, _, _) =>
            {
                calledUrl = url;
                calledModel = model;
                calledKeepAlive = keepAlive;
                calledNumCtx = numCtx;
            })
            .ReturnsAsync(new PreloadOutcome(true));
        fleet.Catalog
            .Setup(c => c.GetRunningModelNamesAsync(DesktopUrl, It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { Model }));

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(result.LoadAccepted);
        Assert.True(result.ResidencyConfirmed);
        Assert.NotNull(result.PreloadDurationMs);
        Assert.Equal(DesktopUrl, calledUrl);
        Assert.Equal(Model, calledModel);
        Assert.Equal(900, calledKeepAlive); // desktop class default
        Assert.Equal(8192, calledNumCtx); // explicit intent, applied as min(intent, selected ceiling)
    }

    // ------------------------------------------------------------------
    //  Task #184: SSD engram offloading — preload UseMmap injection (AC 8)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PreloadAsync_MmapProfile_PassesUseMmapTrueToLoadCall()
    {
        // AC 8: the selected (target, model) profile carries UseMmap == true → the preload
        // load call pins options.use_mmap (the catalog client emits it in the generate body).
        var fleet = DesktopThenServer(recommendations: UseMmapStore((Model, "Desktop", true)));
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(capture.Called);
        Assert.Equal(DesktopUrl, capture.Url);
        Assert.True(capture.UseMmap); // mmap flag forwarded to the load call
    }

    [Fact]
    public async Task PreloadAsync_NonMmapProfile_PassesNullUseMmap()
    {
        // AC 8 (negative): a profile whose node flag is false → the load call receives null
        // (no use_mmap pinning; the generate body stays exactly as the #187 policy shapes it).
        var fleet = DesktopThenServer(recommendations: UseMmapStore((Model, "Desktop", false)));
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(capture.Called);
        Assert.Null(capture.UseMmap);
    }

    [Fact]
    public async Task PreloadAsync_NoStore_PassesNullUseMmap_TestHostCompat()
    {
        // AC 8 (test-host compat): no recommendation store registered (the trailing optional
        // ctor param) → the load call receives null (fail-open; existing hosts unaffected).
        var fleet = DesktopThenServer(); // recommendations: null
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(capture.Called);
        Assert.Null(capture.UseMmap);
    }

    [Fact]
    public async Task PreloadAsync_MmapProfileOnOtherTarget_PassesNullUseMmap()
    {
        // AC 8 (per-target): the mmap flag lives on a DIFFERENT target's node — the selected
        // Desktop target has no mmap profile → null (the lookup is per (target, model)).
        var fleet = DesktopThenServer(recommendations: UseMmapStore((Model, "Server", true)));
        var capture = ScriptPreloadLoad(fleet, DesktopUrl, Model);

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.True(capture.Called);
        Assert.Null(capture.UseMmap);
    }

    [Fact]
    public async Task PreloadAsync_LoadRejectedAndResidencyAbsent_IsFailSoft()
    {
        var fleet = DesktopThenServer();
        fleet.Catalog
            .Setup(c => c.PreloadModelAsync(
                It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PreloadOutcome(false, "http 503"));
        fleet.Catalog
            .Setup(c => c.GetRunningModelNamesAsync(DesktopUrl, It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<IReadOnlyList<string>>(new string[0]));

        var result = await fleet.Sut.PreloadAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.False(result.LoadAccepted);
        Assert.False(result.ResidencyConfirmed);
        Assert.NotNull(result.Reason);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task PreviewAsync_MakesZeroLoadCalls()
    {
        // The strict catalog mock has NO PreloadModelAsync / GetRunningModelNamesAsync setup:
        // any call on the preview path would throw and fail this test.
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.Null(result.LoadAccepted);
        Assert.Null(result.ResidencyConfirmed);
        Assert.Null(result.PreloadDurationMs);
    }

    [Fact]
    public async Task ResidentTarget_IsReportedInCandidateEvaluation()
    {
        var fleet = DesktopThenServer(
            executionStates: new Dictionary<RoutingTarget, TargetExecutionState>
            {
                [(RoutingTarget)"Desktop"] = State((RoutingTarget)"Desktop", inFlight: 0, Model),
                [(RoutingTarget)"Server"] = State((RoutingTarget)"Server", inFlight: 0)
            });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.True(result!.Candidates.First(c => c.Target == "Desktop").IsResident);
        Assert.False(result.Candidates.First(c => c.Target == "Server").IsResident);
    }

    // ------------------------------------------------------------------
    //  Task #215: admin availability, role aliases, recommendation ceilings
    // ------------------------------------------------------------------

    [Fact]
    public async Task PreloadAsync_AvailabilityDisabledTarget_SkipsAndSelectsEnabledPeer()
    {
        // AC1: an admin-disabled target (the /monitor + targets.json toggle) is skipped by the
        // shared routability predicate even when online; the enabled peer is selected.
        var fleet = DesktopThenServer(
            availabilityFlags: new Dictionary<string, bool> { ["Desktop"] = false });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Server", result!.SelectedTarget);
        var desktop = result.Candidates.First(c => c.Target == "Desktop");
        Assert.False(desktop.Eligible);
        Assert.Equal("not routable (disabled/offline)", desktop.SkipReason);
        Assert.True(result.Candidates.First(c => c.Target == "Server").Eligible);
    }

    [Fact]
    public async Task PreloadAsync_PinnedAvailabilityDisabledTarget_ReturnsNoEligibleTarget()
    {
        // AC1 (pin): a pin overrides SELECTION, never the safety gates — pinning the
        // admin-disabled target produces the single-candidate 503 shape.
        var fleet = DesktopThenServer(
            availabilityFlags: new Dictionary<string, bool> { ["Desktop"] = false });

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, "Desktop");

        Assert.Null(result!.SelectedTarget);
        Assert.Null(result.Error);
        Assert.Contains("no eligible target", result.Reason);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("Desktop", candidate.Target);
        Assert.Equal("not routable (disabled/offline)", candidate.SkipReason);
    }

    [Fact]
    public async Task PreloadAsync_RoleAlias_ResolvesActiveRecommendation()
    {
        // AC2 (service half): the virtual role alias translates to the active recommended
        // native model BEFORE fleet-catalog resolution; the result reports the native name.
        var store = ActiveStore(new Dictionary<string, string> { ["senior_developer"] = Model });
        var fleet = DesktopThenServer(recommendations: store);

        var result = await fleet.Sut.PreviewAsync("senior_developer", null, 8192, null);

        Assert.NotNull(result);
        Assert.Null(result!.Error);
        Assert.NotNull(result.SelectedTarget);
        Assert.Equal(Model, result.Model);
    }

    [Fact]
    public async Task PreloadAsync_RoleAlias_NoStore_LiteralResolutionUnchanged()
    {
        // AC2 (permissive pin): without a store the alias is NOT translated — it is treated as
        // a literal model name and misses the fleet catalog (today's behavior preserved).
        var fleet = DesktopThenServer();

        var result = await fleet.Sut.PreviewAsync("senior_developer", null, 8192, null);

        Assert.Equal("model not found", result!.Error);
        Assert.Null(result.SelectedTarget);
    }

    [Fact]
    public async Task PreloadAsync_RecommendationCeiling_ClampsDenseCandidate()
    {
        // AC3: a benchmark-verified per-node ceiling LOWER-only-clamps the capability ceiling
        // (DenseShow CMax = 131,072 → 49,152): an intent within the clamped ceiling qualifies
        // and pins num_ctx ≤ the ceiling; an intent above it is skipped with the clamped value.
        var store = ActiveStore(ceilings: new[] { (Model, "Desktop", 49_152), (Model, "Server", 49_152) });
        var fleet = DesktopThenServer(recommendations: store);

        var within = await fleet.Sut.PreviewAsync(Model, null, 40_000, null);
        Assert.Equal("Desktop", within!.SelectedTarget);
        var candidate = within.Candidates.First(c => c.Target == "Desktop");
        Assert.True(candidate.Eligible);
        Assert.Equal(49_152, candidate.ContextCeiling);
        Assert.Equal(40_000, within.AppliedNumCtx); // min(intent, clamped ceiling)
        Assert.Contains("context ceiling 49152 covers intent 40000", within.Reason);

        var above = await fleet.Sut.PreviewAsync(Model, null, 60_000, null);
        Assert.Null(above!.SelectedTarget);
        Assert.All(above.Candidates, c =>
        {
            Assert.False(c.Eligible);
            Assert.Equal("context ceiling 49152 below intent 60000", c.SkipReason);
            Assert.Equal(49_152, c.ContextCeiling);
        });
    }

    [Fact]
    public async Task PreloadAsync_RecommendationCeiling_MoeNeverQualifiesAboveCeiling()
    {
        // AC3 (regression guard): the MoE extensible capacity (native 1,048,576) is far above
        // the 131,072 benchmark ceiling — without the clamp this node would qualify for an
        // explicit intent of 200,000 and inject options.num_ctx above the verified ceiling.
        const string MoeModel = "qwen4:35b-a3b";
        var store = ActiveStore(ceilings: (MoeModel, "Server", 131_072));
        var fleet = CreateFleet(
            [Target("Server", ServerUrl, 98_304)],
            new Dictionary<string, (JsonArray, IReadOnlyDictionary<string, JsonObject>)>
            {
                [ServerUrl] = (TagsBody((MoeModel, 20_000_000_000L)),
                    new Dictionary<string, JsonObject> { [MoeModel] = MoeShow(35_000_000_000L, 262_144, 1_048_576) })
            },
            recommendations: store);

        var result = await fleet.Sut.PreviewAsync(MoeModel, null, 200_000, null);

        Assert.Null(result!.SelectedTarget);
        var candidate = Assert.Single(result.Candidates);
        Assert.False(candidate.Eligible);
        Assert.Equal(131_072, candidate.ContextCeiling);
        Assert.Equal("context ceiling 131072 below intent 200000", candidate.SkipReason);
    }

    [Fact]
    public async Task PreloadAsync_RecommendationCeiling_AboveCapacity_FailOpen()
    {
        // AC3 (lower-only pin): a ceiling ABOVE the capability capacity never raises it —
        // the candidate keeps the capability-derived 131,072.
        var store = ActiveStore(ceilings: new[] { (Model, "Desktop", 262_144), (Model, "Server", 262_144) });
        var fleet = DesktopThenServer(recommendations: store);

        var result = await fleet.Sut.PreviewAsync(Model, null, 8192, null);

        Assert.Equal("Desktop", result!.SelectedTarget);
        Assert.All(result.Candidates, c => Assert.Equal(131_072, c.ContextCeiling));
    }

    [Fact]
    public async Task PreloadAsync_Parameterless_WithClampedRecommendationCeiling_SucceedsInsteadOf503()
    {
        // Regression guard (#215): when recommended.json lowers a node's ceiling (e.g. 131,072 → 49,152),
        // parameterless preload (contextIntentTokens: null) must clamp summaryCapacity by the node ceiling
        // so soft intent does not exceed the clamped ContextCeiling and reject all targets with 503.
        var store = ActiveStore(ceilings: new[] { (Model, "Desktop", 49_152), (Model, "Server", 49_152) });
        var fleet = DesktopThenServer(recommendations: store);

        var result = await fleet.Sut.PreviewAsync(Model, null, contextIntentTokens: null, null);

        Assert.NotNull(result);
        Assert.Equal("Desktop", result.SelectedTarget);
        Assert.Equal(49_152, result.ContextIntentTokens);
        Assert.All(result.Candidates, c =>
        {
            Assert.True(c.Eligible);
            Assert.Equal(49_152, c.ContextCeiling);
        });
    }
}
