using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using OllamaRouter.Endpoints.RouterApi.Agents;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Benchmark;
using OllamaRouter.Endpoints.RouterApi.Cartography;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Context;
using OllamaRouter.Endpoints.RouterApi.Fleet;
using OllamaRouter.Endpoints.RouterApi.Info;
using OllamaRouter.Endpoints.RouterApi.Models;
using OllamaRouter.Endpoints.RouterApi.Preload;
using OllamaRouter.Endpoints.RouterApi.Recommendations;
using OllamaRouter.Endpoints.RouterApi.Sessions;
using OllamaRouter.Endpoints.RouterApi.SessionAffinity;
using OllamaRouter.Endpoints.RouterApi.Targets;
using OllamaRouter.Endpoints.RouterApi.Vram;
using OllamaRouter.Endpoints.RouterApi.Wallets;
using OllamaRouter.Middleware;
using OllamaRouter.Security;
using OllamaRouter.Services.Hardware;
using OllamaRouter.Services.Recommendations;

namespace OllamaRouter.Endpoints;

/// <summary>
/// Single source of truth for the runtime OpenAPI document of the router management API
/// (task #51): the document is generated per request by the .NET 10 built-in generator
/// (first-party <c>Microsoft.AspNetCore.OpenApi</c> package; AOT-safe, schemas resolve from
/// the source-generated <c>OllamaRouterJsonSerializerContext</c> via the app's
/// <c>HttpJsonOptions</c>) and is served at exactly <c>GET /api/router/openapi.json</c>
/// (document name <see cref="DocumentName"/> + the <c>{documentName}</c> route parameter).
/// <para>
/// Scope: the 46 <c>/api/router/*</c> management operations ONLY (monitor, Ollama-compatible
/// hybrid and YARP routes are excluded via <see cref="OpenApiOptions.ShouldInclude"/>, and the
/// document endpoint's own template route is dropped). The security requirement is derived by
/// calling the production <see cref="ApiSecurityPolicy.IsProtectedRoute"/> on each route
/// template, so the document can never drift from the enforced set (23 protected operations
/// in default mode; <c>ApiSecurity.RequireKeyForAllEndpoints: true</c> protects every route).
/// </para>
/// <para>
/// All per-operation work (request bodies, the response status matrix, security + 401) is
/// done by the DOCUMENT transformer, which the .NET 10 generator runs as the FINAL pass
/// (order: built-in operation construction → user operation transformers → document
/// transformers). The router endpoints read <c>HttpRequest.Body</c> manually (no
/// <c>[FromBody]</c> metadata), so the built-in path creates no request body for them and
/// derives only the <c>TypedResults</c> responses — no error matrix, no 401, no security.
/// Replacing the response set wholesale and setting the request body explicitly in the
/// final pass is the single choke point that sees every operation's final state.
/// </para>
/// </summary>
public static class RouterOpenApiConventions
{
    /// <summary>The OpenAPI document name (the served URL is <c>/api/router/openapi.json</c>).</summary>
    public const string DocumentName = "openapi";

    /// <summary>
    /// The route pattern the document is mapped at. The <c>{documentName}</c> parameter MUST be
    /// kept (removing it is documented as not recommended): any other single-segment
    /// <c>*.json</c> name resolves no registered document (404).
    /// </summary>
    public const string DocumentRoute = "/api/router/{documentName}.json";

    /// <summary>
    /// Registers the API Explorer + OpenAPI generation services with the router conventions
    /// (3.1 spec, <c>/api/router/*</c>-only scope, named component schemas, document
    /// transformer). Idempotent with respect to the API Explorer providers; called once from
    /// <c>AddOllamaRouterCore</c> so the production host and the full-pipeline test hosts
    /// stay identical.
    /// </summary>
    public static IServiceCollection AddRouterOpenApi(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddOpenApi(DocumentName, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;

            // NOTE: no OpenApiOptions.CreateSchemaReferenceId is set on purpose. The named
            // component schemas of the DTO records are registered explicitly by the document
            // transformer (first registration wins, keyed by the type's simple name), and the
            // generator inlines every other node (nested DTOs, primitives, Nullable<T> of the
            // [FromQuery] parameters) with its exact type. Keying by the simple type name
            // would instead collapse ALL Nullable<T> parameter schemas into one colliding
            // "Nullable`1" component (first registration wins → e.g. int? keepAliveSeconds
            // documented as the first-registered bool?) and emit orphan "String" components.

            // Keep ONLY the /api/router/ management operations (relative paths are
            // lowercase, no leading slash) and explicitly drop the document endpoint's own
            // template route (any casing of the {documentName} parameter) so it never
            // appears as an operation of itself.
            options.ShouldInclude = description =>
            {
                if (string.IsNullOrWhiteSpace(description.RelativePath) ||
                    !description.RelativePath.StartsWith("api/router/", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var leaf = description.RelativePath[(description.RelativePath.LastIndexOf('/') + 1)..];
                return !(leaf[0] == '{' &&
                         leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            };

            options.AddDocumentTransformer(RouterOpenApiDocumentTransformer.TransformAsync);
        });

        return services;
    }
}

/// <summary>
/// Document-level transformer (task #51): sets <c>info</c> (title / description / the same
/// assembly informational version <c>GET /api/router/info</c> reports), declares the
/// <c>RouterApiKey</c> security scheme with the task #50 key-storage / rotation contract,
/// and finalizes EVERY operation: attaches the JSON request bodies the endpoints read from
/// <c>HttpRequest.Body</c> manually (no <c>[FromBody]</c> binding metadata exists for the
/// generator to discover), replaces the response set with the per-operation status-code
/// matrix (success responses resolve to the named component schemas of the DTO records;
/// errors use the endpoint's real error payload), and — and ONLY where the production
/// <see cref="ApiSecurityPolicy.IsProtectedRoute"/> says so (called with the route template)
/// — applies the <c>RouterApiKey</c> security requirement plus the 401 response. Metadata
/// (operationId / tags / summary / description / parameters) is NOT touched here: it flows
/// from the endpoints' <c>WithName/WithTags/WithSummary/WithDescription</c>.
/// Reflection-free: only the <c>Microsoft.OpenApi</c> model is touched (AOT-safe).
/// </summary>
internal static class RouterOpenApiDocumentTransformer
{
    public const string SecuritySchemeName = "RouterApiKey";

    public static async Task TransformAsync(
        OpenApiDocument document,
        Microsoft.AspNetCore.OpenApi.OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "OllamaRouter Management API",
            Description =
                "Management API of the OllamaRouter fleet gateway: dynamic multi-Ollama-target " +
                "routing with hardware-aware context sizing and cloud overflow, fleet hardware " +
                "profiling, model benchmarking, the zero-config model catalog & fleet cartography, " +
                "fleet operations (VRAM reclaim / fleet unload, dynamic context evaluation, " +
                "router-owned model pre-load) and in-app fleet / router configuration. " +
                "The Ollama-compatible inference surface (chat, generate, tags, ps, models) and " +
                "the YARP proxy are outside this document.",
            Version = RouterApiEndpointsExtensions.GetRouterVersion()
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes[SecuritySchemeName] =
            new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "base64url",
                Description =
                    "API key (task #50): the raw 32-byte base64url key is accepted via " +
                    "'Authorization: Bearer <key>' (preferred) OR the 'X-Api-Key: <key>' header " +
                    "(OpenAPI cannot express the second header on the same scheme). The default " +
                    "key is auto-generated in config/default-key.dat (DPAPI-wrapped on Windows, " +
                    "file mode 0600 on Unix) and auto-rotated every ApiSecurity.DefaultKeyRotationHours " +
                    "(default 24 h) with NO grace period — re-read the key after a 401. User keys " +
                    "persist only as salted SHA-256 hashes (unique 16-byte salt + SHA256(salt ‖ key)) in config/api-keys.json. 401 responses carry " +
                    "'WWW-Authenticate: Bearer' plus the OllamaErrorResponse JSON body. The " +
                    "requirement is derived from the production ApiSecurityPolicy default set " +
                    "(config-affecting routes + key management); ApiSecurity.RequireKeyForAllEndpoints=true " +
                    "protects EVERY route (including this document endpoint)."
            };

        // Finalize every operation (see the class-level note on transformer ordering).
        if (document.Paths is { } paths)
        {
            foreach (var (path, pathItem) in paths)
            {
                if (pathItem.Operations is not { } operations)
                {
                    continue;
                }

                foreach (var (operationType, operation) in operations)
                {
                    await ApplyOperationAsync(
                        document, operation, context,
                        operationType.ToString().ToUpperInvariant(), path,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task ApplyOperationAsync(
        OpenApiDocument document,
        OpenApiOperation operation,
        Microsoft.AspNetCore.OpenApi.OpenApiDocumentTransformerContext context,
        string method,
        string path,
        CancellationToken cancellationToken)
    {
        var spec = Specs.TryGetValue(CreateSpecKey(method, path), out var matched)
            ? matched
            : new RouterOperationSpec(typeof(object), responses: []);

        // Request body (the router endpoints read HttpRequest.Body manually — no [FromBody]
        // metadata exists for the generator to discover).
        if (spec.RequestBodyType is not null)
        {
            var bodySchema = await GetNamedSchemaAsync(
                document, context, spec.RequestBodyType, cancellationToken).ConfigureAwait(false);
            operation.RequestBody = new OpenApiRequestBody
            {
                Description = spec.RequestBodyDescription,
                Required = spec.RequestBodyRequired,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new OpenApiMediaType { Schema = bodySchema } }
            };
        }
        else
        {
            // The generator auto-derives a request body from the TypedResult of endpoints that
            // declare an HttpRequest parameter (the manual-body pattern); drop it where the
            // operation takes no body (GETs, DELETEs, the rotate endpoint, ...).
            operation.RequestBody = null;
        }

        // Response matrix: replace the generator's responses with the endpoint's real contract
        // (success + every documented error status; the schemas are the named component
        // references of the DTO records, never anonymous objects).
        var responses = new OpenApiResponses();
        foreach (var (code, schemaType, responseDescription) in spec.Responses)
        {
            var responseSchema = await GetNamedSchemaAsync(
                document, context, schemaType, cancellationToken).ConfigureAwait(false);
            responses[code] = new OpenApiResponse
            {
                Description = responseDescription,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new OpenApiMediaType { Schema = responseSchema } }
            };
        }

        // Security: derived from the PRODUCTION policy called with the route template (the
        // single- and two-segment logic match their templates; exactly 23 of the 46 operations
        // match). A 401 response is documented on exactly those operations.
        if (ApiSecurityPolicy.IsProtectedRoute(method, path))
        {
            operation.Security =
            [
                new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(SecuritySchemeName, document)] = []
                }
            ];
            var unauthorizedSchema = await GetNamedSchemaAsync(
                document, context, typeof(OllamaErrorResponse), cancellationToken).ConfigureAwait(false);
            responses["401"] = new OpenApiResponse
            {
                Description =
                    "Missing or invalid API key. Carries 'WWW-Authenticate: Bearer' plus the " +
                    "OllamaErrorResponse JSON body; there is NO rotation grace period — re-read " +
                    "the key after a 401.",
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new OpenApiMediaType { Schema = unauthorizedSchema } }
            };
        }

        operation.Responses = responses;
    }

    /// <summary>
    /// Resolves <paramref name="type"/> to a $ref against a NAMED component schema
    /// (<c>#/components/schemas/{Type.Name}</c>): the 10.x schema service inlines root schemas
    /// (componentization only applies to nested/parameter nodes), so the generated schema is
    /// registered in <c>components.schemas</c> explicitly (first registration wins; later
    /// operations reuse the reference) and the $ref is returned.
    /// </summary>
    private static async Task<IOpenApiSchema> GetNamedSchemaAsync(
        OpenApiDocument document,
        Microsoft.AspNetCore.OpenApi.OpenApiDocumentTransformerContext context,
        Type type,
        CancellationToken cancellationToken)
    {
        var schema = await context.GetOrCreateSchemaAsync(
            type, null, cancellationToken).ConfigureAwait(false);
        if (schema is OpenApiSchemaReference)
        {
            return schema;
        }

        var components = document.Components ??= new OpenApiComponents();
        components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        if (!components.Schemas.ContainsKey(type.Name))
        {
            components.Schemas[type.Name] = schema;
        }

        return new OpenApiSchemaReference(type.Name, document);
    }

    private static readonly IReadOnlyDictionary<string, RouterOperationSpec> Specs =
        new Dictionary<string, RouterOperationSpec>(StringComparer.Ordinal)
        {
            ["GET /api/router/info"] = new(typeof(RouterInfoResponse),
                [("200", typeof(RouterInfoResponse), "Router identity, version, fleet summary and active features.")]),

            ["GET /api/router/fleet"] = new(typeof(RouterFleetResponse),
                [("200", typeof(RouterFleetResponse), "Full fleet hardware topology (configured targets in configuration order, Cloud pseudo-target last).")]),

            ["GET /api/router/hardware"] = new(typeof(NodeHardwareProfile),
                [("200", typeof(NodeHardwareProfile), "The local node's own hardware profile (cached after the first probe).")]),

            ["GET /api/router/fleet/hardware"] = new(typeof(RouterFleetHardwareResponse),
                [("200", typeof(RouterFleetHardwareResponse), "Fleet hardware topology (parallel peer probes, fail-soft per node).")]),

            ["PUT /api/router/fleet/hardware/*"] = new(requestBodyType: typeof(NodeHardwareProfile),
                requestRequired: true,
                requestDescription:
                    "The hardware profile to store for the target (manual push for bare Ollama " +
                    "targets without a router daemon). 'nodeName' is required.",
                responses:
                [
                    ("200", typeof(NodeHardwareProfile), "The stored profile."),
                    ("400", typeof(OllamaErrorResponse), "Invalid or missing hardware profile body (nodeName required)."),
                    ("404", typeof(OllamaErrorResponse), "target not found: {targetName}")
                ]),

            ["POST /api/router/fleet/hardware/*/probe"] = new(typeof(NodeHardwareProfile),
                responses:
                [
                    ("200", typeof(NodeHardwareProfile), "The stored profile (provenance \"local\" for the local bash probe, \"ssh\" for the remote ssh probe) — the explicit probe is authoritative and REPLACES the stored profile (including \"manual\" ones)."),
                    ("400", typeof(OllamaErrorResponse), "Remote target without a configured sshUser (set it via PUT /api/router/targets/{targetName} before probing)."),
                    ("404", typeof(OllamaErrorResponse), "target not found: {targetName}"),
                    ("502", typeof(OllamaErrorResponse), "Probe failure (launch failure, unreachable host, ssh auth failure, timeout, non-Linux remote or missing marker frame — the stored profile is untouched).")
                ]),

            ["POST /api/router/benchmark"] = new(requestBodyType: typeof(RouterBenchmarkRequest),
                requestDescription:
                    "Optional: a null/absent body is valid and benchmarks ALL effective non-Cloud " +
                    "targets. A malformed body → 400. 'target' null/absent = all effective targets; " +
                    "'roles'/'model' filter the catalog candidates (null/empty = all). " +
                    "'excludedModels' (task #152) = the optional per-target run-scoped exclusion map " +
                    "(target name → model names, both case-insensitive): excluded models are skipped for " +
                    "THIS RUN ONLY (no rows, no pull, no benchmark) and are NEVER persisted (the persisted " +
                    "results, targets-speed.json and the catalog are untouched; a follow-up run or a router " +
                    "restart never remembers them). Unknown target keys and unknown model names are silently " +
                    "ignored as no-ops; an absent/empty map is exactly the pre-#152 behavior.",
                responses:
                [
                    ("202", typeof(RouterBenchmarkRunResponse), "Accepted and queued (non-blocking — the run loop drains the targets sequentially in the background)."),
                    ("400", typeof(OllamaErrorResponse), "Malformed request body."),
                    ("404", typeof(OllamaErrorResponse), "target not found: {target}"),
                    ("409", typeof(OllamaErrorResponse), "benchmark run already in progress")
                ]),

            ["GET /api/router/benchmark/candidates"] = new(typeof(RouterBenchmarkCandidatesResponse),
                [("200", typeof(RouterBenchmarkCandidatesResponse), "The per-target candidate plan (task #152): one row per effective non-Cloud target (configuration order) with the stored fleet-hardware profile (null when unknown — no probe triggered) and the EXACT catalog candidate set the run loop would benchmark, each with its pre-flight fit verdict (Fits / Pruned / Assumed) + the largest surviving ladder context (capped by nativeContext; 0 when Pruned). Read-only, keyless in default mode.")]),

            ["GET /api/router/benchmark/results"] = new(typeof(RouterBenchmarkResultsResponse),
                [("200", typeof(RouterBenchmarkResultsResponse), "Every known target result (persisted or in-flight; in-flight rows carry status \"Running\").")]),

            ["DELETE /api/router/benchmark/results"] = new(typeof(RouterBenchmarkClearedResponse),
                [("200", typeof(RouterBenchmarkClearedResponse), "Results cleared (in-memory + benchmarks.json + benchmark-seeded speed entries; \"learned\" entries untouched; in-flight runs keep running).")]),

            ["GET /api/router/models"] = new(typeof(RouterModelsResponse),
                [("200", typeof(RouterModelsResponse), "Zero-config model capability catalog (merged fleet catalog + cloud syntheses).")]),

            ["GET /api/router/cloud/models"] = new(typeof(RouterCloudModelsResponse),
                [("200", typeof(RouterCloudModelsResponse), "Full Ollama Cloud catalog (ollama.com/api/tags, 30-min cached) merged with fleet-discovered cloud models. source: live | stale | fleet | none.")]),

            ["GET /api/router/models/*"] = new(typeof(RouterModelDetailResponse),
                responses:
                [
                    ("200", typeof(RouterModelDetailResponse), "Capability detail + per-target qualification matrix (Cloud pseudo-target never listed; cloud-only models carry an empty matrix)."),
                    ("404", typeof(OllamaErrorResponse), "model not found")
                ]),

            ["GET /api/router/cartography"] = new(typeof(RouterCartographyResponse),
                [("200", typeof(RouterCartographyResponse), "Fleet cartography: nodes, per-model deployment matrix and the flat loaded-process list (snapshot reads; never triggers an /api/ps refresh).")]),

            ["POST /api/router/vram/reclaim"] = new(requestBodyType: typeof(RouterVramReclaimRequest),
                requestDescription:
                    "Optional: an absent/empty body is valid, a malformed body falls through to the " +
                    "query values, and an explicit body is authoritative per field (body wins over " +
                    "query: the vram-reclaim pattern). 'target' null/absent + 'location' null/absent = " +
                    "ALL effective targets (fail-soft per target; the Cloud pseudo-target is never part " +
                    "of the effective list); 'target' wins over 'location' (location is ignored, even if " +
                    "unsupported — no 400); 'location' supports only \"local\" (case-insensitive; selects " +
                    "every TargetLocation.Local-classified effective target; zero Local matches or an empty " +
                    "fleet → 404 'target not found: local'; any other value → 400, validated before the " +
                    "empty-fleet check); 'disableTarget' default false.",
                responses:
                [
                    ("200", typeof(RouterVramReclaimResponse), "Reclaim report (fail-soft: success:false + message \"no targets configured\" when the effective target list is empty, named-target and fleet-wide paths only; unreachable daemons fail soft per target)."),
                    ("400", typeof(OllamaErrorResponse), "location not supported: {location} — only \"local\" is supported; the value is ignored when a target name is given"),
                    ("404", typeof(OllamaErrorResponse), "target not found: {target} / target not found: local")
                ]),

            ["POST /api/router/fleet/unload"] = new(requestBodyType: typeof(RouterVramReclaimRequest),
                requestDescription:
                    "Exact alias of POST /api/router/vram/reclaim (identical handler, parameters and " +
                    "response shape). Optional: an absent/empty body is valid, a malformed body falls " +
                    "through to the query values, and an explicit body is authoritative per field " +
                    "(body wins over query). 'target' null/absent + 'location' null/absent = ALL effective " +
                    "targets (fail-soft per target; the Cloud pseudo-target is never part of the effective " +
                    "list); 'target' wins over 'location' (location is ignored, even if unsupported — no " +
                    "400); 'location' supports only \"local\" (case-insensitive; selects every " +
                    "TargetLocation.Local-classified effective target; zero Local matches or an empty fleet " +
                    "→ 404 'target not found: local'; any other value → 400, validated before the " +
                    "empty-fleet check); 'disableTarget' default false.",
                responses:
                [
                    ("200", typeof(RouterVramReclaimResponse), "Unload report (fail-soft: success:false + message \"no targets configured\" when the effective target list is empty, named-target and fleet-wide paths only; unreachable daemons fail soft per target)."),
                    ("400", typeof(OllamaErrorResponse), "location not supported: {location} — only \"local\" is supported; the value is ignored when a target name is given"),
                    ("404", typeof(OllamaErrorResponse), "target not found: {target} / target not found: local")
                ]),

            ["POST /api/router/context/evaluate"] = new(requestBodyType: typeof(RouterContextEvaluateRequest),
                requestRequired: true,
                requestDescription:
                    "Required: 'model' (non-empty) and 'estimatedTokens' (>= 1); a malformed body " +
                    "falls through to validation (400). 'clientRequestedNumCtx' mirrors the client's " +
                    "static options.num_ctx (if any).",
                responses:
                [
                    ("200", typeof(RouterContextEvaluateResponse), "Stateless routing + dynamic context sizing preview (no LLM inference)."),
                    ("400", typeof(OllamaErrorResponse), "model is required / estimatedTokens must be >= 1"),
                    ("503", typeof(OllamaErrorResponse), "no available routing target")
                ]),

            ["POST /api/router/models/pull"] = new(requestBodyType: typeof(OllamaRouterModelPullRequest),
                requestRequired: true,
                requestDescription:
                    "Required: 'model' (a valid name[:tag] model reference — the tag IS the " +
                    "quantization selector in the Ollama registry); 'target' (a fleet target name; " +
                    "null/absent = the primary target fallback: 'Local' when present+enabled, else the " +
                    "first enabled effective target, else the first effective target — resolved LIVE " +
                    "from the options monitor, so runtime-added targets work); 'aliasContext' (>= 1; " +
                    "when set, the daemon additionally creates the derived model '{name}:{tag}-{ctx}' " +
                    "alias via POST /api/create with parameters.num_ctx = aliasContext after the pull).",
                responses:
                [
                    ("200", typeof(OllamaRouterModelPullEvent), "Streaming NDJSON (text/x-ndjson): one OllamaRouterModelPullEvent per line (started → progress* → [alias_started → alias_created] → success; 'present' replaces the progress lines when the model is already on the target; a terminal 'error' event with stage 'pull' | 'alias' replaces the success). The target's /api/tags catalog cache is refreshed after the success (the cartography matrix shows the model + alias immediately)."),
                    ("400", typeof(OllamaErrorResponse), "Invalid model reference / aliasContext <= 0 / the computed alias collides with the model name / the resolved target is not an Ollama-protocol target."),
                    ("404", typeof(OllamaErrorResponse), "Unknown target name (or no fleet targets configured)."),
                    ("409", typeof(OllamaErrorResponse), "Target disabled or offline (fresh liveness probe).")
                ]),

            ["POST /api/router/models/*"] = new(requestBodyType: typeof(RouterModelPreloadRequest),
                requestDescription:
                    "Optional: an absent/empty body is valid, a malformed body falls through to the " +
                    "query values, and an explicit body is authoritative per field (body wins over " +
                    "query). 'keepAliveSeconds' (-1 = indefinite, positive = seconds; 0 / <= -2 → " +
                    "400), 'contextIntentTokens' (>= 1), 'target' (pin overrides selection, not the " +
                    "safety gates).",
                responses:
                [
                    ("200", typeof(RouterModelPreloadResponse), "Selection report + applied keep_alive / num_ctx (fail-soft: a failed load/confirmation is 200 with loadAccepted/residencyConfirmed false, never 5xx)."),
                    ("400", typeof(OllamaErrorResponse), "Invalid preload path (missing /preload suffix), keepAliveSeconds or contextIntentTokens validation."),
                    ("404", typeof(OllamaErrorResponse), "model or pinned target unknown."),
                    ("503", typeof(OllamaErrorResponse), "no capable target available for the requested context (candidates carry the skip reasons).")
                ]),

            ["POST /api/router/models/uninstall"] = new(requestBodyType: typeof(RouterModelUninstallRequest),
                requestRequired: true,
                requestDescription:
                    "Required: 'model' (non-blank model name, no URI escaping needed — namespaced " +
                    "names with slashes travel verbatim in the JSON body) and 'targets' (a " +
                    "non-empty array with at least one non-blank target name; target names are " +
                    "matched case-insensitively against the configured effective targets, the " +
                    "canonical configured names are echoed in the response, and the Cloud " +
                    "pseudo-target is never a valid target — no OllamaTargetOptions → 404). An " +
                    "absent/empty/malformed JSON body, a blank 'model' or an empty/blank " +
                    "'targets' list → 400. DESTRUCTIVE + PERSISTENT (key-protected in default " +
                    "mode): the model files are permanently deleted from the selected nodes.",
                responses:
                [
                    ("200", typeof(RouterModelUninstallResponse), "Per-target execution report IN REQUEST ORDER (fail-soft: a single target's daemon 404 'model not found' or an unreachable daemon is 200 with that row's success:false + error — it never aborts the remaining targets)."),
                    ("400", typeof(OllamaErrorResponse), "Absent/empty/malformed JSON body, blank 'model' or empty/blank 'targets' list."),
                    ("404", typeof(OllamaErrorResponse), "model not found: {model} (fleet-wide check) / target not found: {name} (checked BEFORE any daemon delete call — zero deletes issued)."),
                    ("503", typeof(OllamaErrorResponse), "model uninstall service is not available (minimal hosts without the registered service).")
                ]),

            ["GET /api/router/preload/preview"] = new(typeof(RouterModelPreloadResponse),
                responses:
                [
                    ("200", typeof(RouterModelPreloadResponse), "Side-effect-free preview: the EXACT same selection as the POST with zero daemon calls (loadAccepted/residencyConfirmed/preloadDurationMs null)."),
                    ("400", typeof(OllamaErrorResponse), "model query parameter is required / keepAliveSeconds or contextIntentTokens validation."),
                    ("404", typeof(OllamaErrorResponse), "model or pinned target unknown."),
                    ("503", typeof(OllamaErrorResponse), "no capable target available for the requested context.")
                ]),

            ["GET /api/router/config"] = new(typeof(RouterConfigResponse),
                [("200", typeof(RouterConfigResponse), "Full live router configuration (NO key material — the apiSecurity section carries settings only; the Cloud pseudo-target is never in targets).")]),

            ["PUT /api/router/config"] = new(requestBodyType: typeof(UpdateRouterConfigRequest),
                requestRequired: true,
                requestDescription:
                    "Required: a partial per-section update — any subset of cloud / dynamicContext / " +
                    "recording / resilience / pricing (all five null/absent → 400). Persists ONLY the " +
                    "provided sections to config/config.json (merge) and applies them to the live " +
                    "options (no restart).",
                responses:
                [
                    ("200", typeof(UpdateRouterConfigResponse), "Success echo with the resulting FULL configuration (config omitted on failure)."),
                    ("400", typeof(UpdateRouterConfigResponse), "Validation failure (success:false, config omitted)."),
                    ("500", typeof(UpdateRouterConfigResponse), "Persistence failure (success:false, NO in-memory change).")
                ]),

            ["POST /api/router/targets"] = new(requestBodyType: typeof(AddTargetRequest),
                requestRequired: true,
                requestDescription:
                    "Required: 'name' (non-empty, <= 64 chars, no / \\ :, not \"Cloud\") and 'url' " +
                    "(absolute http(s)); 'testConnectionFirst' default true (an immediate liveness " +
                    "probe runs before persisting; probe failure → 422 with a retry hint).",
                responses:
                [
                    ("201", typeof(AddTargetResponse), "Created: the target row + probe/reporting data (target immediately routable)."),
                    ("400", typeof(AddTargetResponse), "Invalid body (success:false, error set)."),
                    ("409", typeof(AddTargetResponse), "a target named '{name}' already exists (success:false)."),
                    ("422", typeof(AddTargetResponse), "Connection test failed: target unreachable — retry with testConnectionFirst:false (success:false, nothing persisted)."),
                    ("500", typeof(AddTargetResponse), "Persistence failure (success:false, nothing applied).")
                ]),

            ["PUT /api/router/targets/*"] = new(requestBodyType: typeof(UpdateTargetRequest),
                requestRequired: true,
                requestDescription:
                    "Required: partial target update — null/absent = no change (all four null → 400); " +
                    "hardwareHint:\"\" clears the hint; 'url' must be an absolute http(s) URI; " +
                    "'maxParallel' >= 1. An 'enabled' change takes effect on the very next routing " +
                    "decision.",
                responses:
                [
                    ("200", typeof(UpdateTargetResponse), "Updated target (success:true)."),
                    ("400", typeof(UpdateTargetResponse), "Validation failure (success:false)."),
                    ("404", typeof(UpdateTargetResponse), "target not found: {name} (success:false)."),
                    ("500", typeof(UpdateTargetResponse), "Persistence failure (success:false, NO in-memory change).")
                ]),

            ["DELETE /api/router/targets/*"] = new(typeof(DeleteTargetResponse),
                responses:
                [
                    ("200", typeof(DeleteTargetResponse), "Target removed (success:true)."),
                    ("404", typeof(DeleteTargetResponse), "target not found: {name} (success:false)."),
                    ("500", typeof(DeleteTargetResponse), "Persistence failure (success:false, NO in-memory change).")
                ]),

            ["POST /api/router/targets/*/reset-streak"] = new(typeof(ResetTargetStreakResponse),
                responses:
                [
                    ("200", typeof(ResetTargetStreakResponse), "Streak reset: streak 0 and status \"Closed\" — the target is immediately routable on the next routing decision (no restart, no config write; liveness / availability / leases untouched)."),
                    ("404", typeof(ResetTargetStreakResponse), "target not found: {name} (success:false; also for the 'Cloud' pseudo-target, checked before the streak-service availability).")
                ]),

            ["POST /api/router/fleet/reset-streaks"] = new(typeof(ResetFleetStreaksResponse),
                responses:
                [
                    ("200", typeof(ResetFleetStreaksResponse), "Fleet-wide streak reset: resetCount = the number of targets whose previousStreak was above zero, plus the per-target previousStreak/reset rows (effective targets in configuration order, Cloud pseudo-target last when cloud overflow is enabled; idempotent — a second call reports resetCount 0).")
                ]),

            ["GET /api/router/api-keys"] = new(typeof(ApiKeysListResponse),
                responses:
                [
                    ("200", typeof(ApiKeysListResponse), "Masked user key list (name + timestamps ONLY — never the hash or the raw key; empty array when none exist)."),
                    ("500", typeof(OllamaErrorResponse), "router API key store is not available in this host")
                ]),

            ["POST /api/router/api-keys"] = new(requestBodyType: typeof(ApiKeyCreateRequest),
                requestRequired: true,
                requestDescription:
                    "Required: 'name' (<= 64 chars, no whitespace / slash / colon / control " +
                    "characters, case-insensitively unique); 'validFor' is an OPTIONAL integer " +
                    "NUMBER OF HOURS (e.g. 168 = 7 days; omitted/null = no expiry; < 1 → 400).",
                responses:
                [
                    ("201", typeof(ApiKeyCreatedResponse), "Created: the raw base64url key is returned EXACTLY ONCE (only its salted SHA-256 hash — unique 16-byte random salt + SHA256(salt ‖ key) — is persisted in config/api-keys.json)."),
                    ("400", typeof(OllamaErrorResponse), "invalid name or validFor < 1"),
                    ("409", typeof(OllamaErrorResponse), "an API key named '{name}' already exists"),
                    ("500", typeof(OllamaErrorResponse), "persistence failure or missing key store")
                ]),

            ["DELETE /api/router/api-keys/*"] = new(typeof(ApiKeyDeletedResponse),
                responses:
                [
                    ("200", typeof(ApiKeyDeletedResponse), "Deleted (success:true)."),
                    ("404", typeof(ApiKeyDeletedResponse), "API key not found: {name} (success:false)."),
                    ("500", typeof(OllamaErrorResponse), "router API key store is not available in this host")
                ]),

            ["POST /api/router/api-keys/default/rotate"] = new(typeof(ApiKeyRotatedResponse),
                responses:
                [
                    ("200", typeof(ApiKeyRotatedResponse), "Rotated: the NEW raw default key (returned exactly once; also logged at INFO) — the previous default key is dead instantly (no grace period, same semantics as an auto-rotation tick)."),
                    ("500", typeof(OllamaErrorResponse), "router API key store is not available in this host")
                ]),

            ["GET /api/router/monitor/sessions"] = new(typeof(RouterSessionUsageListResponse),
                responses:
                [
                    ("200", typeof(RouterSessionUsageListResponse), "The stored per-session aggregates, most-recently-active first (token totals always present; currency/cloudValue/electricityCost/savings/actualCloudCost/cost omitted when no token price rate is configured; actualCloudCost = the Cloud target's own token value / actual cloud spend, 0.0 when no cloud usage; cost = actualCloudCost + electricityCost = the actual money spent).")
                ]),

            ["GET /api/router/monitor/sessions/*"] = new(typeof(RouterSessionUsageDetailResponse),
                responses:
                [
                    ("200", typeof(RouterSessionUsageDetailResponse), "The session's totals (including the top-level actualCloudCost — the Cloud target's own token value / actual cloud spend — and cost = actualCloudCost + electricityCost, the total actual spend) plus the per-target breakdown (configured fleet order, Cloud last, historical targets appended after; cost figures computed at read time from the currently configured Pricing; the Cloud row carries electricityCost 0 and savings 0)."),
                    ("404", typeof(OllamaErrorResponse), "session not found: {sessionId}")
                ]),

            ["GET /api/router/monitor/agents"] = new(typeof(RouterAgentUsageListResponse),
                responses:
                [
                    ("200", typeof(RouterAgentUsageListResponse), "All known agents, most-recently-active first (tie-break agentId ordinal). Each row carries the today/last7Days/total RAW-counter blocks (token totals always present) plus LIFETIME cost figures — computed over ALL stored days at read time (re-pricing safe): cloudValue/electricityCost/savings/actualCloudCost/cost omitted when no usable pricing source is configured; actualCloudCost = the paid-cloud rows' token value (0.0 when none); cost = actualCloudCost + electricityCost.")
                ]),

            ["GET /api/router/monitor/agents/*"] = new(typeof(RouterAgentUsageDetailResponse),
                responses:
                [
                    ("200", typeof(RouterAgentUsageDetailResponse), "The agent's lifetime totals (token totals always present) and lifetime cost figures (all stored days, computed at read time: currency/cloudValue/electricityCost/savings omitted when no usable pricing source is configured; actualCloudCost = the paid-cloud rows' token value, 0.0 when none; cost = actualCloudCost + electricityCost), plus the per-day breakdown (all stored days, ascending) and the NESTED per-target → per-model breakdown (configured fleet order, Cloud last, historical targets appended after; the per-target rows carry cloudValue/electricityCost/savings and the nested model rows carry raw counters only; the Cloud target row carries electricityCost 0 and savings 0)."),
                    ("404", typeof(OllamaErrorResponse), "agent not found: {agentId}")
                ]),

            ["GET /api/router/wallets"] = new(typeof(RouterWalletListResponse),
                [("200", typeof(RouterWalletListResponse), "Every relevant agent's Virtual Wallet (the union of the explicit policy keys, the statistics-known agents and the durable top-up keys; the \"*\" template row is excluded), sorted by agent id. All USD figures are rounded to 4 decimals; a null policy means the agent is unlimited.")]),

            ["GET /api/router/wallets/*"] = new(typeof(RouterWalletItem),
                responses:
                [
                    ("200", typeof(RouterWalletItem), "The agent's full wallet state (policy with the isWildcard flag when the \"*\" fallback applies, caps, spend, in-flight, durable credit adjustment, reset baseline, remaining budgets; USD rounded to 4 decimals)."),
                    ("404", typeof(OllamaErrorResponse), "wallet not found: {agentId} (unknown agent: no statistics row, no explicit policy, no durable wallet state and no configured \"*\" wildcard)")
                ]),

            ["PUT /api/router/wallets/*"] = new(requestBodyType: typeof(SetWalletPolicyRequest),
                requestRequired: true,
                requestDescription:
                    "Required: FULL policy replace — absent fields disable the corresponding cap " +
                    "and an absent enforcement normalizes to \"warn\" (matching " +
                    "AgentWalletPolicyOptions.Normalize). Persisted to config/config.json under " +
                    "OllamaRouter:Wallets:Agents:{agentKey} before the in-memory apply. The " +
                    "literal \"*\" agent id manages the fleet-wide wildcard default policy.",
                responses:
                [
                    ("200", typeof(RouterWalletMutationResponse), "Success echo with the post-operation wallet."),
                    ("400", typeof(RouterWalletMutationResponse), "Validation failure (negative/non-finite caps, windowDays < 1, unknown enforcement value, blank agent id; success:false)."),
                    ("500", typeof(RouterWalletMutationResponse), "Persistence failure (success:false, NO in-memory change).")
                ]),

            ["POST /api/router/wallets/*"] = new(requestBodyType: typeof(AdjustWalletRequest),
                requestRequired: true,
                requestDescription:
                    "Required: the ADJUST action, registered as the terminal catch-all " +
                    "/api/router/wallets/{tail} with the mandatory trailing \"/adjust\" suffix " +
                    "(missing suffix → 404). 'addUsd' = delta top-up (a negative delta is a " +
                    "legal operator debit); 'setAdjustmentUsd' = absolute cumulative top-up " +
                    "(mutually exclusive with 'addUsd'); 'resetGlobal' = move the global " +
                    "measurement start point to today (the top-up SURVIVES). At least one field " +
                    "is required; unknown agents are allowed (pre-provisioned credits).",
                responses:
                [
                    ("200", typeof(RouterWalletMutationResponse), "Success echo with the post-operation wallet."),
                    ("400", typeof(RouterWalletMutationResponse), "Validation failure (all-absent, addUsd + setAdjustmentUsd together, non-finite values; success:false)."),
                    ("404", typeof(OllamaErrorResponse), "invalid wallet adjust path: the trailing \"/adjust\" suffix is missing.")
                ]),

            ["DELETE /api/router/wallets/*"] = new(typeof(RouterWalletMutationResponse),
                responses:
                [
                    ("200", typeof(RouterWalletMutationResponse), "Clean slate: the explicit policy is removed from config/config.json FIRST, then the durable adjustment state is cleared (echo = the post-delete wallet status, typically \"unlimited\"; success:true)."),
                    ("404", typeof(OllamaErrorResponse), "wallet not found: {agentId} (unknown agent — checked BEFORE any mutation)."),
                    ("500", typeof(RouterWalletMutationResponse), "Persistence failure (success:false, state/wallets.json UNTOUCHED — the config write happens first).")
                ]),

            ["POST /api/router/sessions/affinity/release"] = new(typeof(RouterSessionAffinityReleaseResponse),
                responses:
                [
                    ("200", typeof(RouterSessionAffinityReleaseResponse), "The release result: released is true iff a live lease was found and removed; false for unknown, TTL-expired or already-released sessions (idempotent)."),
                    ("400", typeof(OllamaErrorResponse), "X-OllamaRouter-Session-Id header is required")
                ]),

            ["GET /api/router/recommendations"] = new(typeof(FleetRecommendations),
                [("200", typeof(FleetRecommendations), "The live role recommendation matrix (role → NATIVE model + per-node context ceilings + MoE baselines); stable empty shape (generatedAt null, empty roles/models) when nothing is active — read-only, no key required in default mode.")]),

            ["POST /api/router/recommendations/generate"] = new RouterOperationSpec(null,
                responses:
                [
                    ("200", typeof(RouterRecommendationsGeneratedResponse), "Recomputed from the benchmark results + fleet hardware profiles, persisted to <stateDir>/recommended.json (atomic write) and activated in the live store — the Stage-1 ceilings + dense clamp/inject + MoE baseline take effect immediately."),
                    ("409", typeof(OllamaErrorResponse), "no benchmark results available; run POST /api/router/benchmark first")
                ]),

            ["POST /api/router/recommendations/apply"] = new RouterOperationSpec(null,
                responses:
                [
                    ("200", typeof(RouterRecommendationsAppliedResponse), "Idempotent re-activation of <stateDir>/recommended.json into the live store (after a manual edit, a fleet/target change, or a router restart); reports the per-target ceilings now enforced."),
                    ("409", typeof(OllamaErrorResponse), "no recommendations file; run POST /api/router/recommendations/generate first")
                ]),

            ["POST /api/router/admin/shutdown"] = new(typeof(RouterShutdownResponse),
                responses:
                [
                    ("202", typeof(RouterShutdownResponse), "Accepted: the graceful host shutdown is in progress — the 202 body is fully delivered first (the stop signal fires on response start, then Kestrel drains the in-flight request); stopping is true and processId is the daemon's own process id. The graceful stop lets the hosted statistics persistence flush its in-memory state on ApplicationStopped.")
                ])
        };

    /// <summary>
    /// Canonical spec-table key: <c>METHOD /a/b/{any}</c> with static segments lowercased and
    /// every route parameter collapsed to <c>*</c> (robust to the casing/spelling of the
    /// emitted catch-all templates).
    /// </summary>
    private static string CreateSpecKey(string method, string path)
    {
        var segments = path.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var canonical = string.Join(
            "/",
            segments.Select(segment =>
                segment[0] == '{'
                    ? "*"
                    : segment.ToLowerInvariant()));
        return method.ToUpperInvariant() + " /" + canonical;
    }
}

/// <summary>
/// The documented contract of one router operation: the optional JSON request body type
/// (+ required flag / merge-semantics description) and the response matrix
/// (status code string → schema type → description). All schema types are the AOT
/// source-generated DTO records of <c>OllamaRouterJsonSerializerContext</c>.
/// </summary>
internal sealed record RouterOperationSpec(
    Type? requestBodyType,
    bool requestRequired = false,
    string? requestDescription = null,
    (string Code, Type SchemaType, string Description)[] responses = null!)
{
    public Type? RequestBodyType { get; } = requestBodyType;
    public bool RequestBodyRequired { get; } = requestRequired;
    public string? RequestBodyDescription { get; } = requestDescription;
    public (string Code, Type SchemaType, string Description)[] Responses { get; } = responses;

    /// <summary>Bodyless operation: only the response matrix (no request body).</summary>
    public RouterOperationSpec(Type responseType, (string, Type, string)[] responses)
        : this(null, false, null, responses)
    {
    }
}
