# Pre-Release Review Report — OllamaRouter (2026-12-25)

Comprehensive pre-release review focused on **pure Ollama routing**, the **Setup Wizard & Install Model Wizard**, the **Desktop App & Client/Daemon**, and **configuration, security & release packaging**.

Every finding below was verified directly against the current source tree at commit `d1d682b`.

> **Remediation scope note:** All **Critical, High, and Medium** code bugs (excluding product/architecture-decision items and CI matrix changes noted below) are scheduled across 4 fix streams, each following the `test-writer` → `bug-fixer` → `code-reviewer` → checkpoint commit workflow. **UX improvements** (Section 5) and **Low-only** findings are explicitly deferred for review after bug fixes.

---

## Executive Summary & Release Blockers

| # | Area | Severity | Summary | Status |
|---|------|----------|---------|--------|
| 1 | Pure Ollama Routing | **Critical** | Tagless model names (implicit `:latest`) fail catalog lookup, hot-affinity scoring, weight/quantization lookup, and preload residency checks | Stream 1 |
| 2 | Pure Ollama Routing | **Critical** | `DispatchLoopAsync` skips Open-circuit primary and pinned targets, falsely logging *"half-open trial already in flight"* and returning 503 for an online target | Stream 1 |
| 3 | Pure Ollama Routing | **Critical** | 4 KB `ResponseCapturingStream` ring buffer causes false `502`s on streaming `/api/generate` (~650+ tokens) and drops token/wallet accounting on >4 KB non-streaming responses | Stream 1 |
| 4 | Backend / Packaging | **Critical** | `RouterRecommendationEndpoints.PersistAtomically` crashes with `500 DirectoryNotFoundException` on relative `StateDirectory` (`state/state/recommended.json.tmp`) in packaged releases | Stream 2 |
| 5 | Wizards / Backend | **Critical** | Pipe deadlock in `LocalOllamaConfigurator.DefaultScriptRunnerCore` on macOS/Linux install & update (`WaitForExitAsync` before draining redirected stdout/stderr) | Stream 3 |
| 6 | Wizards / Backend | **Critical** | Post-install micro-benchmark in Install Model Wizard always fails for non-catalog models and clobbers `benchmarks.json` status | Stream 2 |
| 7 | Desktop App | **Critical** | `SettingsViewModel` mutates `ApiKeys` `ObservableCollection` on a thread-pool thread → Avalonia cross-thread crash | Stream 4 |
| 8 | Desktop App | **Critical** | `EditOllamaNodeDialog` & `EditExternalProviderDialog` close before validation, then crash with *"Cannot re-show a closed window"* | Stream 4 |
| 9 | CI / Release | **Critical** | `.github/workflows/ci.yml` cross-compiles Native AOT `win-arm64` (without MSVC ARM64 env) and `osx-arm64` (on Intel runner) | Deferred (CI/untestable locally) |

---

## 1. Pure Ollama Routing

### Critical

#### R1. Tagless model names (implicit `:latest`) fail across the entire routing pipeline
- **Files:**
  - `src/OllamaRouter/Services/Catalog/ModelCatalogCacheService.cs:48-58` (`ModelExistsAsync`), `349-360` (`ExtractModelNames`)
  - `src/OllamaRouter/Services/Routing/RoutingDecisionService.cs:711-715` (`EvaluateFleetTargetAsync`)
  - `src/OllamaRouter/Services/Catalog/ModelMetadataParser.cs:302-315` (`ResolveQuantizationLevel`), `340-353` (`ResolveWeightSize`)
  - `src/OllamaRouter/Services/Preload/ModelPreloadService.cs:163-166` (`ExecuteAsync`), `621-624` (`GetTrackerSnapshot`)
- **Issue:** Ollama's `/api/tags` and `/api/ps` report default-tag models as `<name>:latest`, while standard clients routinely send `"model": "llama3.2"`. `CandidateModelCatalogService` already handles implicit `:latest`, but `ModelCatalogCacheService.ModelExistsAsync` performs only exact lookup. `RoutingDecisionService`, `ModelMetadataParser`, and `ModelPreloadService` share the exact same gap for hot-affinity (`+100`), eviction (`-80`), weight size, quantization, and residency confirmation.
- **Impact:** Tagless requests are disqualified on every Ollama target (`503` or unintended Cloud overflow), miss `POST /api/show` hoster resolution (`502` if only on a remote node), and lose affinity/eviction scoring.

#### R2. `DispatchLoopAsync` skips Open-circuit primary and pinned targets → 60 s `503` lockout
- **Files:**
  - `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:2376-2389` (`DispatchLoopAsync`)
  - `src/OllamaRouter/Services/Routing/RoutingDecisionService.cs:483-507` (`DecideWithEvaluationsDetailedAsync`)
  - `src/OllamaRouter/Services/Monitoring/TargetFailureStreakService.cs:106-140` (`TryReserveTrial`)
- **Issue:** `RoutingDecisionService` intentionally keeps the winner when no fallback exists, and honored `X-OllamaRouter-Target` pins enter `DispatchLoopAsync` directly even when `Open`. `DispatchLoopAsync` gates every candidate with `streak > maxFailures` on `TryReserveTrial`, which returns `false` while `Open` (`elapsed < cooldown`), falsely logging *"half-open trial already in flight; skipping"*.
- **Impact:** Single-node setups (or all-tripped fleets) reject every request with `503` for the entire 60 s cooldown even when the target is online; explicit pins are ignored during cooldown.

#### R3. 4 KB `ResponseCapturingStream` ring buffer causes false `502`s on `/api/generate` and drops token/wallet accounting on >4 KB non-streaming responses
- **Files:**
  - `src/OllamaRouter/Middleware/ResponseCapturingStream.cs:12-17, 65-88` (`MaxTailLength`, `Capture`, `CapturedTail`)
  - `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:1924-1985` (`RouteAndTrackCompletionRequestAsync`), `3151-3282` (`IsResponseComplete`, `TryExtractActualTokens`)
- **Issue:** On `/api/generate`, Ollama writes `"done": true` *before* `"context": [...]` and token counts *after*. At ~650+ total tokens, `"context"` exceeds 4 KB and pushes `{` and `"done": true` out of the buffer. `TryExtractActualTokens` returns `(null, null, null)`, and `IsResponseComplete` marks the request interrupted (`recordedStatusCode = 502`, `success = false`). Non-streaming `/api/chat` or `/api/generate` responses >4 KB similarly lose all token counts.
- **Impact:** Streaming `/api/generate` requests (~650+ tokens) are falsely logged as failed `502`s and excluded from stats, session usage, and wallet billing; >4 KB non-streaming responses lose all token metrics and cloud billing.

### High

#### R4. `POST /api/embed` (and `POST /v1/embeddings`) bypass routing completely
- **Files:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:896-904` (`IsCompletionRequest`), `2632-2640` (`ClassifyRequestProtocol`); `src/OllamaRouter/Parsing/OllamaRequestParser.cs:47-166` (`ParseCompletionRequest`)
- **Issue:** `IsCompletionRequest` matches only `/api/embeddings`, omitting Ollama's current `POST /api/embed` and OpenAI's `POST /v1/embeddings`. `ParseCompletionRequest` ignores `"input"` (string or array) and `/api/generate`'s `"suffix"` (FIM).
- **Impact:** Modern Ollama clients calling `/api/embed` fall through to `GetDefaultHeaderValue()`, bypassing catalog routing, pins, liveness, failover, role aliases, and monitoring (`404`/`502` when model is on a remote node or `Local` is down).

#### R5. YARP passthrough topology freezes at startup and does not strip inbound `Authorization`
- **Files:** `src/OllamaRouter/Extensions/OllamaRouterServiceCollectionExtensions.cs:254-255`; `src/OllamaRouter/ReverseProxy/OllamaReverseProxyConfig.cs:138-151`
- **Issue:** Runtime target add/edit/remove updates completion dispatch (`IHttpForwarder`) but never calls `InMemoryConfigProvider.Update(routes, clusters)`. YARP routes also lack a `RequestHeaderRemove: Authorization` transform (unlike `DispatchHeaderTransformer`).
- **Impact:** After adding a target or changing a URL in Setup Wizard / Fleet tab, `/api/pull`, `/api/delete`, `/api/create`, `/api/copy`, `/api/version` return `404` or hit stale URLs until daemon restart.

#### R6. `RoutePinnedManagementRequestAsync` accepts `X-OllamaRouter-Target: Cloud` → guaranteed `404`
- **Files:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:356-360` (`TryParsePinnedTarget`), `925-1005` (`RoutePinnedManagementRequestAsync`); `src/OllamaRouter/ReverseProxy/OllamaReverseProxyConfig.cs:138-151`
- **Issue:** `Cloud` has no YARP route, yet management requests pinned to `Cloud` set `X-Ollama-Target: Cloud`.
- **Impact:** `POST /api/pull|/api/create|/api/copy` or `DELETE /api/delete` with `X-OllamaRouter-Target: Cloud` always returns `404`.

#### R7. Exact `X-OllamaRouter-Target: Cloud` completion pin bypasses `CloudOverflow.Enabled` and `ResolveCloudModel`
- **Files:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:356-360`, `1344-1380`, `1411-1425`, `2178-2214`
- **Issue:** Exact-match precedence intercepts `"cloud"` / `"Cloud"` before location-scope parsing and never verifies `IsCloudOverflowAvailable(modelName)`.
- **Impact:** Even with `CloudOverflow.Enabled == false`, pinning `cloud` skips sizing/in-flight tracking, forwards the unrewritten local model name to `Local`, echoes `Cloud`, and bills local inference as paid Cloud.

#### R8. Cloud relay failure bookkeeping targets `RoutingTarget.Cloud` instead of the failing relay node
- **Files:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:2448, 2507, 2566-2607`; `src/OllamaRouter/Services/Monitoring/TargetLivenessService.cs:139-160`
- **Issue:** `MarkHardFailureAsync(Cloud)` creates a permanent phantom `Cloud: Offline` slot (never re-probed), fails to mark the broken relay node offline, and `RecordFailure(Cloud)` re-arms the shared `Cloud` circuit to `Open` before secondary relay nodes can be tried.
- **Impact:** Stuck `Cloud = Offline` entry in monitoring and HalfOpen Cloud requests unable to fail over to healthy secondary relays.

#### R9. `OllamaChatClient.NormalizeMessageAsync` drops `AIContent` parts preceding the first image URI or `FunctionResultContent`
- **File:** `src/OllamaRouter/Services/Clients/OllamaChatClient.cs:312-350` (`NormalizeMessageAsync`)
- **Issue:** `rebuilt` is lazily initialized on the first replaced item without copying items `0..i-1`.
- **Impact:** Standard `[TextContent, UriContent]` multimodal messages routed via the converter path silently lose the text prompt.

### Medium

#### R10. In-flight execution counter (`inFlightTarget`) is swapped only *after* `DispatchLoopAsync` returns
- **File:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:1828-1917`
- **Impact:** During failover generations, the dead primary holds `InFlight = 1` while the busy secondary reports `InFlight = 0` for the entire stream, defeating `MaxParallel` and preload busy checks.

#### R11. Thread-safety bug in `ModelCatalogCacheService.RegisterCapabilityCacheKeys`
- **File:** `src/OllamaRouter/Services/Catalog/ModelCatalogCacheService.cs:142-177`
- **Issue:** Mutates a `HashSet<string>` in-place inside `ConcurrentDictionary.AddOrUpdate` while `RefreshDigestAsync` iterates it without locking.
- **Impact:** Under concurrent capability discovery, can throw `InvalidOperationException` or corrupt internal `HashSet` buckets.

#### R12. `GetDefaultHeaderValue()` ignores target liveness
- **File:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:244-248, 278-295, 944-1004`
- **Impact:** `GET /`, `GET /api/version`, and offline-pin management fallbacks still return `"Local"` (`502`) even when healthy remote Ollama nodes are online.

#### R13. `ResetLeasesOnLivenessTransition` misses `Online → Offline → Online` target restarts
- **File:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:869-895, 1577-1579`
- **Impact:** Offline targets are never selected as `target`, so `_lastLivenessState` stays `Online` across restarts and stale auto-shrink/session leases survive daemon restarts.

#### R14. `ContextAutoShrinkManager` does not clamp `RetainedExpanded` to `EffectiveCeiling`, and tag-stripped keys collide across models
- **Files:** `src/OllamaRouter/Services/ContextSizing/ContextAutoShrinkManager.cs:97-105, 134-186`; `src/OllamaRouter/Services/Monitoring/TargetExecutionTracker.cs:302-322`
- **Impact:** Expanding `qwen3:30b-a3b` to 262k can pass `num_ctx: 262144` to `qwen3:235b-a22b` (ceiling 64k) on the same node, and evicting one tag while another stays loaded never resets its lease.

#### R15. `FleetAggregationService` & cloud syntheses ignore `ITargetAvailabilityService.IsEnabled` (and `/api/show` pin hygiene)
- **Files:** `src/OllamaRouter/Services/Catalog/FleetAggregationService.cs:61-75, 436-475, 497-509`; `src/OllamaRouter/Endpoints/OllamaEndpointsExtensions.cs:95-181`
- **Impact:** Targets disabled via `targets.json` still appear in `/api/tags`, `/v1/models`, `/api/ps`, and unpinned `/api/show` (causing `503` on selection). `/api/show` does not trim `X-OllamaRouter-Target`, and `ResolveShowTargetsAsync` skips checking `pinnedTarget.Enabled`.

#### R16. `OllamaRouterOptions.Models` uses case-sensitive `StringComparer.Ordinal`
- **File:** `src/OllamaRouter/Options/OllamaRouterOptions.cs:67`
- **Impact:** Casing differences between `config.json` and requests silently miss `Architecture`, `MaxContextTokens`, and `CloudModel` overrides.

#### R17. `IsPinnedManagementRequest` omits `POST /api/push`, `HEAD`/`POST /api/blobs/*`, and `POST /api/delete`
- **File:** `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:908-916`
- **Impact:** Pinning `X-OllamaRouter-Target: Remote` uploads blobs to `Local` while sending `/api/create` to `Remote`, failing model creation.

#### R18. `RouterOllamaApiClient.SendToOllamaAsync` leaks `HttpResponseMessage` on non-2xx errors and uses a single `ReadAsync`
- **File:** `src/OllamaRouter/Services/Clients/RouterOllamaApiClient.cs:91-126`
- **Impact:** Response streams/connections leak on repeated HTTP errors; chunked error bodies can truncate mid-JSON.

### Low (Deferred)
- **R19.** `TargetLivenessService` concurrency races: non-atomic `TryRemove` on `_inFlightProbes` and unlocked reads of `TargetSlot` fields (`DateTimeOffset` / `long?`) — `src/OllamaRouter/Services/Monitoring/TargetLivenessService.cs:87-131, 549-553`.
- **R20.** `ModelCatalogCacheService.GetModelNamesAsync` never refreshes `_capabilityKeys` digest on 30 s TTL expiry — `src/OllamaRouter/Services/Catalog/ModelCatalogCacheService.cs:102-117, 270-285`.
- **R21.** `ClassifyRequestProtocol` uses exact case-sensitive match while `IsCompletionRequest` uses case-insensitive `StartsWithSegments` (bundled into Stream 1 fix R4) — `src/OllamaRouter/Middleware/OllamaRoutingMiddleware.cs:896-904, 2632-2640`.

---

## 2. Setup Wizard, Install Model Wizard & Backing Endpoints

### Setup Wizard

#### Critical
- **W1. Pipe deadlock in `LocalOllamaConfigurator.DefaultScriptRunnerCore` on macOS/Linux install & update** — `src/OllamaRouter.App/Environment/LocalOllamaConfigurator.cs:1235-1251`. Awaits `process.WaitForExitAsync(ct)` *before* reading redirected `StandardOutput` and `StandardError`; if `install.sh` fills the OS pipe buffer (~16–64 KB), Step 1 deadlocks permanently with `IsBusy = true`.

#### High
- **W2. Completion scaffold ignores `$OLLAMAROUTER_HOME` and fails permanently on read-only install dirs** — `src/OllamaRouter.App/Bootstrap/FirstRunDetector.cs:66-67, 120-134`; `SetupWizardViewModel.cs:55-56`. Default local-only installs under read-only dirs silently fail to write `config/config.json` and re-open the wizard on every launch.
- **W3. `SetupWizardViewModel.GoToAsync` resumes off the UI thread after `InitialStepEntry.ConfigureAwait(false)`** — `src/OllamaRouter.App/ViewModels/Wizard/SetupWizardViewModel.cs:320-367`. Mutates `IsTransitioning`, `SelectedStep`, and `EnvironmentStep.Message*` from a pool thread.
- **W4. `WizardCloudStepViewModel.RevertSelection` runs off UI thread with race on `_applyingRemoteState`** — `src/OllamaRouter.App/ViewModels/Wizard/WizardCloudStepViewModel.cs:478-521`. Can trigger re-entrant selection callbacks after `_applyingRemoteState` flips back to `false`.
- **W5. `WizardBenchmarkStepViewModel` allows clicking "Run benchmarks" and "Clear results" mid-benchmark** — `src/OllamaRouter.App/ViewModels/Wizard/WizardBenchmarkStepViewModel.cs:525, 553-631`. `CanRun()` omits `!IsBenchmarkRunning` (triggers `409`); `CanClear()` omits `!IsBenchmarkRunning && HasResultRows`; `ClearResults()` never clears `Error`; `RunBenchmarks()` calls `NotifyBenchmarkProgressChanged()` off UI thread.
- **W6. `WizardRecommendationsStepViewModel`: uncancellable alias pulls on close, missing `ShowGoToBenchmark` notification, missing `SocketException`/`IOException` catches** — `src/OllamaRouter.App/ViewModels/Wizard/WizardRecommendationsStepViewModel.cs:382-660, 776-780, 851-857, 891-896`. Also `Apply()` skips `LoadMatrix(liveMatrix)` and `IsGenerateAndApplyPrimary` notification, and `LoadMatrix()` omits summary counts.

#### Medium
- **W7. `StopOllamaProcessesAsync` kills child `"ollama"` before parent tray app `"ollama app"` on Windows** — `src/OllamaRouter.App/Environment/LocalOllamaConfigurator.cs:724-748`. Tray app can respawn `ollama serve` with the old port/env.
- **W8. `TryParseOllamaHostLanState` & `TryParseOllamaHostPort` mishandle valid `OLLAMA_HOST` formats** — `src/OllamaRouter.App/Environment/LocalOllamaConfigurator.cs:605-653`. Bare hosts (`0.0.0.0`, `::`), scheme-prefixed hosts (`http://0.0.0.0:11435`), and IPv6 loopback (`[::1]:11435`) return `Unknown`, hiding the LAN toggle.
- **W9. `DetectPortCore` ignores macOS `launchctl` env & `LanStateForRunning` probes only `addresses[0]`** — `src/OllamaRouter.App/Environment/LocalOllamaConfigurator.cs:520-530, 569-585`. Virtual adapters (WSL/Docker/VPN) cause false `Loopback` detection.
- **W10. `WizardBenchmarkStepViewModel` displays bandwidth in `MB/s` (`* 1024.0`, e.g., `1032192 MB/s`) instead of `GB/s` and ignores server `result.Viable`** — `src/OllamaRouter.App/ViewModels/Wizard/WizardBenchmarkStepViewModel.cs:798-800, 889`.
- **W11. `CompositionRoot` fire-and-forget `GoToAsync(3)` & Step 3 `AddTarget` error mapping inconsistency** — `src/OllamaRouter.App/CompositionRoot.cs:90`; `WizardCloudStepViewModel.cs:547-570`.

#### Low (Deferred)
- **W12.** `RunningOllamaProcess` leaks `Process` handles on short-circuit/exception — `LocalOllamaConfigurator.cs:1066-1081`.
- **W13.** macOS `.app` launch only passes `OLLAMA_HOST` via `open --env` (relies on `launchctl` for flash attention / kv cache) — `LocalOllamaConfigurator.cs:777-780`.

### Install Model Wizard

#### High
- **I1. `InstallModelStepViewModel.RefreshAssistAsync` drops keystrokes and clobbers `ModelReference` from a background thread** — `src/OllamaRouter.App/ViewModels/InstallModelWizard/InstallModelStepViewModel.cs:107-112, 144-205`.
- **I2. Horizontal `StackPanel` breaks `TextTrimming` and pushes `StatusText` / `Probe` button off-screen on Steps 2 & 3** — `InstallReviewStepView.axaml:49-54`; `InstallTargetsStepView.axaml:66-104`.
- **I3. Contradictory binding prevents indeterminate benchmark `ProgressBar` from ever rendering** (`IsVisible` requires `>= 0`, `IsIndeterminate` requires `< 0`) — `InstallReviewStepView.axaml:61-63`; `InstallReviewStepViewModel.cs:134-138`.
- **I4. Clicking Back from Step 3 to Step 2 wipes all user target selections, quant overrides, context edits, and `UseMmap` toggles** — `InstallModelWizardViewModel.cs:129-138`; `InstallTargetsStepViewModel.cs:430-647`.

#### Medium
- **I5. Re-running Install leaves stale benchmark state; checkbox stays enabled while running** — `InstallReviewStepViewModel.cs:149-156`; `InstallReviewStepView.axaml:33`.
- **I6. Tagless model prefix match falsely reports `"already present"` & never updates on quant edit** — `InstallTargetsStepViewModel.cs:444-447, 474, 515`.
- **I7. Thread-pool mutation in `InstallTargetsStepViewModel.OnStepEnteredAsync` `finally`, uncancelled probes on close, and leaked `CloseRequestedSignal` subscription** — `InstallTargetsStepViewModel.cs:635-657, 742-751`; `InstallModelWizardWindow.axaml.cs:31`.

### Backing Services & Endpoints

#### Critical
- **B1. Post-install micro-benchmark always fails for non-catalog models (and clobbers `benchmarks.json`)** — `InstallReviewStepViewModel.cs:473-478`; `MicroBenchmarkRunner.cs:846, 922-935`. `FilterCandidates` strictly filters to curated catalog models; any other model yields `allResults.Count == 0` → `BenchmarkRunStatus.Failed`.
- **B2. `RouterRecommendationEndpoints.PersistAtomically` crashes on relative `FilePath`** — `src/OllamaRouter/Endpoints/RouterApi/Recommendations/RouterRecommendationEndpoints.cs:166-176`. `Path.Combine(directory!, path + ".tmp")` doubles the directory (`.../state/state/recommended.json.tmp`) on packaged builds using `"StateDirectory": "state"`.

#### High
- **B3. `MicroBenchmarkRunner.EnsureModelAsync` omits `CandidateIndex`/`CandidateCount`, making progress bar jump backwards** — `MicroBenchmarkRunner.cs:1083-1087, 1151-1158`; `BenchmarkLiveProgress.cs:40-59`.

#### Medium
- **B4. `MicroBenchmarkRunner.RunSingleBenchmarkAsync` classifies every Ollama `"error"` JSON payload as `"oom"`** — `MicroBenchmarkRunner.cs:1409-1416`. Falsely triggers 10 s recovery + `use_mmap = true` retry.
- **B5. Relative URI construction strips URL path prefixes on reverse-proxied Ollama targets** — `ModelPullService.cs:111, 253, 374`; `MicroBenchmarkRunner.cs:40-41, 1110, 1356, 1391`.
- **B6. `ModelPullService.CreateAliasAsync` ignores `"already exists"`, defeating `use_mmap` updates on re-pull** — `ModelPullService.cs:191-196, 386-391`.

#### Low (Deferred)
- **B7.** `MicroBenchmarkRunner.PersistStateSafe` writes `benchmarks.json` non-atomically — `MicroBenchmarkRunner.cs:1601-1623`.

---

## 3. Desktop App & Shared Client/Daemon

### Critical
- **A1. `SettingsViewModel` mutates `ObservableCollection` (`ApiKeys`) on a thread-pool thread → Avalonia cross-thread crash** — `src/OllamaRouter.App/ViewModels/SettingsViewModel.cs:382-400, 572-580`.
- **A2. `EditOllamaNodeDialog` & `EditExternalProviderDialog` close before validation, then crash with *"Cannot re-show a closed window"*** — `EditOllamaNodeDialog.axaml.cs:33-34`; `EditExternalProviderDialog.axaml.cs:34-35`; `FleetTargetsView.axaml.cs:141-156`.

### High
- **A3. `ConnectInstanceDialog` clips Cancel/Connect buttons off-screen (`Height="360"`, `CanResize="False"`) and contradicts API-key requirement** — `ConnectInstanceDialog.axaml:5-57`; `ConnectInstanceDialog.axaml.cs:38-44`; `MainWindowViewModel.cs:257-269`; `AppConnectionService.cs:171-174`.
- **A4. Switching router instances never refreshes `SettingsTab` → clicking Save overwrites the Remote router with Local's config** — `MainWindowViewModel.cs:240-283, 669-680`; `SettingsViewModel.cs:323`.
- **A5. `OllamaRouterDaemonLauncher` sequential stdout/stderr drain can deadlock the daemon** — `src/OllamaRouter.Client/Process/OllamaRouterDaemonLauncher.cs:375-389`.
- **A6. `FleetTargetsView.axaml` never binds `ProbeError` → SSH "Update hardware" probe failures are invisible** — `FleetTargetsView.axaml`; `FleetTargetsViewModel.cs:129, 462-470, 560`.
- **A7. `EditAgentWalletDialog` has `MaxHeight="720"` with no `ScrollViewer` → clips error/status banners and Close button** — `EditAgentWalletDialog.axaml:9-14, 99-116`.
- **A8. `SettingsCloudForm.Build()` converts blank fields to `null` ("no change") → impossible to clear `DefaultModel` or `PreferredRelayTarget`** — `SettingsViewModel.cs:299-302`; `RouterConfigPersistence.cs:530-537, 853-873`.
- **A9. `UninstallDialogViewModel.UninstallAsync` marks unchecked (skipped) targets as failed (`"no result returned by the router"`)** — `UninstallDialogViewModel.cs:134-142`.
- **A10. `MainWindow.OnClosed` can hang as a zombie if `DisposeAsync()` throws; `SemaphoreSlim` disposed without awaiting in-flight commands** — `MainWindow.axaml.cs:57-73`; `MainWindowViewModel.cs:324-341, 665`; `RouterTabViewModel.cs:107, 128-139`.

### Medium
- **A11. `MainWindowViewModel.IsLocalModeChanged()` never notifies `IsLocalMode` or `BaseUrl` → `Restart` button stays visible in Remote mode** — `MainWindowViewModel.cs:605-609`; `MainWindow.axaml:70`.
- **A12. Remote `401 Unauthorized` displays a GREEN `[● Remote]` status pill** — `MainWindowViewModel.cs:409-420`; `DaemonStatusToBrushConverter.cs:30`.
- **A13. `AgentWalletRow.FormattedLimit` emits dangling `" · "` when only one cap is set** — `AgentSessionsViewModel.cs:62-69`.
- **A14. `OllamaRouterDaemonLauncher` does not implement `IDisposable` and `MainWindowViewModel` never disposes `_connection`** — `OllamaRouterDaemonLauncher.cs:45, 106, 150`; `AppConnectionService.cs:142-149`; `MainWindowViewModel.cs:324-341`.
- **A15. `AppConnectionService.SwitchConnectionAsync` disposes and nulls `_client` before constructing the replacement** — `AppConnectionService.cs:103-112, 142-149`.
- **A16. `EditAgentWalletDialogViewModel` never raises `NotifyCanExecuteChanged` on `IsBusy` changes; leaves stale policy/credit inputs after Delete/TopUp/Set** — `EditAgentWalletDialogViewModel.cs:104, 173-180, 345-367, 407-414`.
- **A17. `AgentSessionsViewModel` wallet period-switch race, stale drill-down, and shutdown cancellation error** — `AgentSessionsViewModel.cs:354-399, 421-495, 510-569`.
- **A18. `FleetTargetsView` `Enabled` checkbox stays visually flipped when `TogglePersistedEnabledAsync` fails** — `FleetTargetsView.axaml:44-47`; `FleetTargetsViewModel.cs:34, 675-698`.
- **A19. `MonitorView` `"total"` row displays `📡 total` in Remote green, and first poll misclassifies custom-named targets** — `TargetVisualConverters.cs:37-68`; `MonitorView.axaml:113-118`; `MonitorViewModel.cs:473-539`.
- **A20. `AppUiThread.RunOnUiAsync` (and 4 duplicated copies) runs `action()` on a background thread if UI dispatch throws** — `AppUiThread.cs:48-64` and copies in `MonitorViewModel`, `AgentSessionsViewModel`, `FleetTargetsViewModel`, `CartographyViewModel`.
- **A21. `SettingsPricingForm.ParseRate` and `TargetFieldValidator.ValidatePowerWatts` accept `"NaN"` / `"Infinity"` → JSON serialization crash** — `SettingsViewModel.cs:232`; `TargetFieldValidator.cs:86`.
- **A22. `AgentSessionsView.axaml.cs` passes disabled `MainWindow` as modal owner for Delete confirmation & leaves `ShowDialog` unobserved (also `CartographyView.OnPreloadClick`, which skips refresh)** — `AgentSessionsView.axaml.cs:34-40`; `CartographyView.axaml.cs:37`.
- **A23. `MainWindowViewModel` double-probes on connection switch and never updates daemon status/uptime after startup** — `MainWindowViewModel.cs:240-283, 669-680`.
- **A24. No single-instance handling for `ollamarouter://` protocol launches** (Deferred — feature-sized) — `Program.cs:18-60`; `App.axaml.cs:23-35`.

### Low (Deferred)
- **A25.** `OllamaRouterDaemonLauncher.StartCoreAsync` misses early child exit and ignores `throwWhenOccupied: false` on bind-race — `OllamaRouterDaemonLauncher.cs:298-323`.
- **A26.** `OllamaRouterApiClient` 401 retry inconsistencies & `PullModelAsync` undisposed `HttpRequestMessage` — `OllamaRouterApiClient.cs:601-618, 1019-1027`.
- **A27.** Trimming inconsistencies in Add forms (`SshUser` in `OllamaNodeAddFormViewModel`, `ApiKey` in `ExternalProviderAddFormViewModel`).
- **A28.** `SafeRun.RunCoreAsync` invokes `surfaceError` on a thread-pool thread — `SafeRun.cs:48-63`.
- **A29.** `PresetChipConverter` never highlights the `"Custom"` chip (`null` fails `is string`) — `PresetChipConverter.cs:31-36`.

---

## 4. Configuration, Security & Release Packaging

### Critical (Deferred — CI / Untestable Locally)
- **C1. CI Release workflow cross-compiles Native AOT `win-arm64` (without MSVC ARM64 env) and `osx-arm64` (on Intel runner)** — `.github/workflows/ci.yml:38-51, 79-94, 183-217`. Will likely abort tagged `v*.*.*` GitHub Release creation unless fixed (`msvc-dev-cmd` / native `windows-11-arm` and `macos-15`).

### High
- **C2. Deleting the last target (`"Targets": []`) immediately resurrects `"Local"` from factory `appsettings.json`** — `appsettings.json:130-135`; `RouterConfigPersistence.cs:211-223, 294-296`; `RouterTargetsEndpoints.cs:579-625`. An empty array emits no `OllamaRouter:Targets:0:*` keys to shadow index `0`, so `IConfigurationRoot.Reload()` immediately re-adds `Local`.
- **C3. Fresh installs bind LAN-wide (`http://+:11434/`) with key-free access to destructive Ollama proxy endpoints** (Deferred — intentional maintainer design in `ApiSecurityPolicy.cs`; requires product decision) — `appsettings.json:13`; `ApiSecurityPolicy.cs:25-115`; `OllamaRoutingMiddleware.cs:239-246, 925-957`; `MonitorEndpointsExtensions.cs:64-91`. Any unauthenticated LAN caller can call `DELETE /api/delete`, `POST /api/pull`, `POST /api/create` (with `X-OllamaRouter-Target`), `POST /targets`, `POST /monitor/reclaim-vram`, or consume paid cloud inference.
- **C4. Unguarded `Console.OutputEncoding` & `Console.Title` in `Program.cs` crash headless / Windows Service startups** — `src/OllamaRouter/Program.cs:12-13`; `src/OllamaRouter.Cli/Program.cs:17`. Throws `IOException: The handle is invalid` when started without a console handle; emits raw OSC escape bytes on Unix when redirected.
- **C5. Race condition & unvalidated target leakage in `AddTargetHandler` and lost updates across concurrent target CRUD** — `RouterTargetsEndpoints.cs:134, 244-281, 443, 526, 584, 610`; `RouterConfigPersistence.cs:176-303`. Mutates live `options.CurrentValue.Targets` *before* the 3.5 s reachability probe and outside `_writeGate`.

### Medium
- **C6. `HasExplicitNullModelCatalogUrl` is evaluated once at DI startup, breaking hot-reload of `ModelCatalog:Url`** — `OllamaRouterServiceCollectionExtensions.cs:107-110, 190-203`.
- **C7. `ContentRootPath` / relative `"StateDirectory": "state"` resolve against CWD instead of `AppContext.BaseDirectory`** — `Program.cs:15, 22-33`; `OllamaRouterServiceCollectionExtensions.cs:213-218, 288-296`; `RouterConfigPersistence.cs:169-173`; `package.ps1:92-106`. Launching from outside the install folder misplaces `config/config.json`, `config/default-key.dat`, and `state/`, breaking CLI/App auth (`401`).
- **C8. `publish.ps1` generates a broken `bin/ollamarouter` bash shim (UTF-8 BOM + CRLF), double newline on `VERSION`, and disagrees with Unix install dir (`~/.local/share/OllamaRouter` vs `~/.ollamarouter`)** — `publish.ps1:38-45, 264, 367-437`.

### Low (Deferred)
- **C9.** `POST /targets` throws HTTP `500` on non-boolean JSON property values — `MonitorDtos.cs:20-27`; `MonitorEndpointsExtensions.cs:64-68`.
- **C10.** Changing target `Type` from `OpenAI` to `Ollama` without clearing `apiKey` downgrades the keyring secret into `config/config.json` — `RouterTargetsEndpoints.cs:473-496`; `RouterConfigPersistence.cs:452-474`.
- **C11.** Stale workflow reference `.github/workflows/release.yml` in `OllamaRouter.slnx:3`.

---

## 5. Potential UX Improvements *(Deferred for Review)*

> None of the items below are included in the automated bug-fix streams. They are collected here for post-fix review and prioritization.

### High Impact
1. **First-run Setup Wizard should open the Dashboard on "Finish" instead of closing the app** — `App.axaml.cs:24-33`; `CompositionRoot.cs:93-95`. Keep exit code `0`/`1` for `--wizard` CLI runs, transition to `MainWindow` for interactive first-run. Consider adding a "Run Setup Wizard…" button in Settings.
2. **Stop auto-running `GenerateAndApply()` on every Step 5 entry** — `WizardRecommendationsStepViewModel.cs:851-857`. Skipping Step 4 greets users with a red `409` banner, and Back→Next re-runs alias pulls across every target.
3. **Add tooltip to truncated header `StatusDetail`** — `MainWindow.axaml:62-63`. Multi-sentence port-conflict and `401` hints clip at `MaxWidth="400"`.
4. **Overhaul `PreloadDialog.axaml`** — `PreloadDialog.axaml:22-82`: add column headers to the 7-column candidate table, disable buttons & show a progress bar while loading, add a **Close** button, and render `-1` keep-alive as `"Indefinite"` instead of `"-1s"`.

### Medium Impact
5. **Fix column alignment & labels in `CartographyView.axaml`** — `CartographyView.axaml:29-154`: align node headers with padded model rows (~11 px shift), replace raw `"stale: False"` with a badge, color liveness via `LivenessToBrushConverter`, add model tooltips and empty states.
6. **Improve `SettingsView.axaml` feedback & secret handling** — `SettingsView.axaml:21-149`: bind `Save Configuration` `IsEnabled="{Binding IsLoaded}"`, show save confirmation banner, widen/wrap label column (240 px clips), format API key timestamps, add **Copy** & **Dismiss** buttons on one-time key callouts.
7. **Fix `EditExternalProviderDialog` API-key clear UX** — `EditExternalProviderDialog.axaml:61-67`: replace contradictory placeholder (`"leave blank = no change, empty = clear"`) with an explicit **"Clear stored API key"** checkbox.
8. **Convert UTC timestamps to local time & add tooltips/empty states in `MonitorView` and `AgentSessionsView`** — `MonitorView.axaml:35-321`; `AgentSessionsView.axaml:78-216`. Add headers to the per-model spend drill-down table and replace fixed-width model columns with star-sizing + tooltips.
9. **Wizard table layout, empty states & copy polish** — `WizardBenchmarkStepView.axaml:96-176`; `WizardRecommendationsStepView.axaml:102-196`; `WizardTargetsStepView.axaml:77`; `WizardCloudStepView.axaml:53`; `WizardEnvironmentStepViewModel.cs:181-183, 277-303, 346-366`:
   - Constrain/wrap `Auto` error/reason columns so sibling columns aren't crushed.
   - Add Results table headers and empty states in Steps 4 & 5.
   - Show `"disabled"` instead of blank on disabled Step 2 targets.
   - Fix `"all local GPU are busy"` → `"GPUs"` in Step 3.
   - Fix Step 1 port message when `OllamaDetectedPort` is `11436`–`11440` (only `:11434` needs freeing for the router); add in-progress message to `StartOllama()`; auto-start router after `ToggleLan()` moves Ollama off `:11434`.
10. **Polish `InstallModelWizard` & `UninstallDialog` buttons/states**: disable Quick Tag chips when input is empty/invalid; hide `"No fleet targets to install on."` while fetching; avoid showing two Primary buttons (`Install` + `Done`) simultaneously after completion; hide `Error` `TextBlock` when empty; hide `Cancel` in `UninstallDialog` once `HasResults` is `true` and add a busy indicator.

### Low Impact
11. **Add `IsDefault="True"` / `IsCancel="True"` across all dialog windows** for consistent Enter submit / Escape dismiss.
12. **Format `EditAgentWalletDialog` status badge** via `WalletStatusTextConverter` (instead of raw lowercase `"ok"`/`"blocked"`) and set `TargetNullValue='-'` on `LifetimeSpendText`.
13. **Avoid wholesale `FleetRows.Clear()` every 3 s in `MonitorViewModel`** so optimistic checkbox flips and focus aren't interrupted mid-toggle.

---

## 6. Verified Clean Areas

- **Runtime assets & Native AOT packaging:** `models.json`, `ollama-cloud-pricing.json`, `linux-hardware-probe.sh`, `monitor.html`, and `icon.ico` exist, are embedded, and load via `GetManifestResourceStream`. Native libraries publish side-by-side without collisions across the 3 binaries.
- **JSON / Native AOT serialization:** All `JsonSerializer.*` and endpoint serialization sites across `OllamaRouter`, `OllamaRouter.Client`, `OllamaRouter.Cli`, and `OllamaRouter.App` use source-generated `JsonSerializerContext` overloads.
- **Default API-key bootstrap & rotation:** `DefaultKeyRotationHostedService.StartAsync` awaits the initial key-load/rotation tick before Kestrel accepts requests; `OllamaRouterApiClient` retries once on `401` after re-reading the default key.
- **Corrupt `config.json` handling:** Startup pre-validation and runtime reload are fail-open; `RouterConfigPersistence` strips comments and blocks saves without mutating corrupt files.
- **`ApiSecurityPolicy` route coverage:** All 52 mapped routes were checked; all 23 `/api/router/*` admin/config/key/wallet/benchmark/pull/uninstall/probe/shutdown routes match their exact paths, trailing slashes, and HTTP methods.
