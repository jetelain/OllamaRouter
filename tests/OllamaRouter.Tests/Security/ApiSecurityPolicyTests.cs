using OllamaRouter.Security;

namespace OllamaRouter.Tests.Security;

/// <summary>
/// Unit tests for the default API-key-protected route set (task #50): the full include matrix
/// (every template incl. {name} parameterization, case-insensitive paths, method sensitivity)
/// and the exclude matrix (POST /targets, reads, runtime actions, proxy / unknown paths, wrong
/// methods on protected paths).
/// </summary>
public class ApiSecurityPolicyTests
{
    // ------------------------------------------------------------------
    //  Default protected set (include matrix)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("GET", "/api/router/config")]
    [InlineData("PUT", "/api/router/config")]
    [InlineData("POST", "/api/router/targets")]
    [InlineData("PUT", "/api/router/targets/{alpha}")]
    [InlineData("DELETE", "/api/router/targets/{alpha}")]
    [InlineData("PUT", "/api/router/fleet/hardware/{targetName}")]
    [InlineData("POST", "/api/router/benchmark")]
    [InlineData("DELETE", "/api/router/benchmark/results")]
    [InlineData("GET", "/api/router/api-keys")]
    [InlineData("POST", "/api/router/api-keys")]
    [InlineData("DELETE", "/api/router/api-keys/{name}")]
    [InlineData("POST", "/api/router/api-keys/default/rotate")]
    [InlineData("POST", "/api/router/admin/shutdown")]
    // Task #95: the failure-streak reset admin actions (key-protected in default mode).
    [InlineData("POST", "/api/router/fleet/reset-streaks")]
    [InlineData("POST", "/api/router/targets/{name}/reset-streak")]
    // Task #125: the model pull (it mutates a target daemon, like POST /api/router/benchmark).
    [InlineData("POST", "/api/router/models/pull")]
    // Task #126: the destructive model uninstall (deletes model files from node disks).
    [InlineData("POST", "/api/router/models/uninstall")]
    [InlineData("POST", "/api/router/models/uninstall/")] // trailing slash (endpoint-routing semantics)
    // Task #143: the daemon-side explicit hardware probe (admin operation: it launches an
    // outbound ssh to remote targets).
    [InlineData("POST", "/api/router/fleet/hardware/{targetName}/probe")]
    [InlineData("POST", "/api/router/fleet/hardware/Peer/probe")]
    [InlineData("post", "/Api/Router/Fleet/Hardware/PEER/PROBE")] // case-insensitive path + method
    [InlineData("POST", "/api/router/fleet/hardware/Peer/probe/")] // trailing slash (endpoint-routing semantics)
    [InlineData("post", "/Api/Router/Models/UNINSTALL")] // case-insensitive path + method
    public void IsProtectedRoute_DefaultSet_IncludesConfigAffectingRoutes(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected");
    }

    [Theory]
    [InlineData("PUT", "/api/router/targets/Local")]
    [InlineData("DELETE", "/api/router/targets/remote-node")]
    [InlineData("PUT", "/api/router/fleet/hardware/Peer")]
    [InlineData("DELETE", "/api/router/api-keys/staging")]
    public void IsProtectedRoute_TemplateRoutes_MatchSingleSegmentParameterization(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected");
    }

    [Theory]
    [InlineData("POST", "/api/router/targets/Local/reset-streak")]
    [InlineData("POST", "/api/router/targets/remote-node/reset-streak")]
    [InlineData("post", "/api/router/targets/LOCAL/RESET-STREAK")] // case-insensitive name + suffix
    [InlineData("POST", "/api/router/targets/Local/reset-streak/")] // trailing slash (endpoint-routing semantics)
    public void IsProtectedRoute_ResetStreakTemplate_MatchesTwoSegmentParameterization(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected (task #95)");
    }

    [Theory]
    [InlineData("get", "/api/router/config")]
    [InlineData("post", "/Api/Router/Targets")]
    [InlineData("DeLeTe", "/api/router/benchmark/results")]
    public void IsProtectedRoute_MatchesCaseInsensitively(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected (case-insensitive)");
    }

    [Fact]
    public void IsProtectedRoute_TrailingSlash_MatchesEndpointRoutingSemantics()
    {
        // Endpoint routing ignores trailing slashes; the path-based match mirrors it.
        Assert.True(ApiSecurityPolicy.IsProtectedRoute("GET", "/api/router/config/"));
        Assert.True(ApiSecurityPolicy.IsProtectedRoute("POST", "/api/router/targets/"));
    }

    // ------------------------------------------------------------------
    //  Virtual Wallet management surface (task #200)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("PUT", "/api/router/wallets")]
    [InlineData("POST", "/api/router/wallets")] // defensive: only GET is mapped on the collection
    [InlineData("DELETE", "/api/router/wallets")]
    [InlineData("PUT", "/api/router/wallets/nightcode")]
    [InlineData("POST", "/api/router/wallets/nightcode/adjust")]
    [InlineData("DELETE", "/api/router/wallets/nightcode")]
    // Slash-tolerant prefix: multi-segment ids + the emitted OpenAPI templates.
    [InlineData("PUT", "/api/router/wallets/team/a/b")]
    [InlineData("POST", "/api/router/wallets/team/a/b/adjust")]
    [InlineData("DELETE", "/api/router/wallets/{agentId}")]
    [InlineData("PUT", "/api/router/wallets/{agentId}")]
    [InlineData("POST", "/api/router/wallets/{tail}")]
    public void IsProtectedRoute_WalletWrites_AreProtected(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected");
    }

    [Theory]
    [InlineData("GET", "/api/router/wallets")]
    [InlineData("GET", "/api/router/wallets/nightcode")]
    [InlineData("GET", "/api/router/wallets/nightcode/adjust")]
    [InlineData("GET", "/api/router/wallets/{agentId}")]
    [InlineData("PATCH", "/api/router/wallets")]
    [InlineData("PATCH", "/api/router/wallets/nightcode")]
    [InlineData("PUT", "/api/router/wallet/")]
    public void IsProtectedRoute_WalletReadsAndNearMisses_AreOpen(string method, string path)
    {
        // GETs stay keyless (read-only); PATCH is not a mapped wallet verb; the singular
        // "/api/router/wallet/" is an unrelated path.
        Assert.False(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must stay open");
    }

    [Theory]
    [InlineData("PUT", "/Api/Router/Wallets/NightCode")]
    [InlineData("post", "/api/router/WALLETS/nightcode/ADJUST")]
    [InlineData("DELETE", "/api/router/wallets/nightcode/")] // trailing slash
    public void IsProtectedRoute_WalletWrites_MatchCaseInsensitivelyAndTrailingSlashes(string method, string path)
    {
        Assert.True(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must be protected");
    }

    // ------------------------------------------------------------------
    //  Excludes (default mode)
    // ------------------------------------------------------------------

    [Fact]
    public void IsProtectedRoute_MonitorAvailabilityToggle_StaysOpen()
    {
        // POST /targets (the monitor availability toggle) is runtime state, not persistent
        // config — it is NOT in the protected set even though POST /api/router/targets is.
        Assert.False(ApiSecurityPolicy.IsProtectedRoute("POST", "/targets"));
        Assert.False(ApiSecurityPolicy.IsProtectedRoute("PUT", "/targets"));
        Assert.False(ApiSecurityPolicy.IsProtectedRoute("GET", "/targets"));
    }

    [Theory]
    [InlineData("GET", "/api/router/info")]
    [InlineData("GET", "/api/router/fleet")]
    [InlineData("GET", "/api/router/fleet/hardware")]
    [InlineData("GET", "/api/router/hardware")]
    [InlineData("GET", "/api/router/models")]
    [InlineData("GET", "/api/router/models/llama3:8b")]
    [InlineData("GET", "/api/router/cartography")]
    [InlineData("GET", "/api/router/benchmark/results")]
    [InlineData("GET", "/api/router/preload/preview")]
    [InlineData("POST", "/api/router/models/llama3/preload")]
    [InlineData("GET", "/api/router/models/uninstall")] // wrong method on the #126 uninstall route
    [InlineData("DELETE", "/api/router/models/uninstall")] // wrong method on the #126 uninstall route
    [InlineData("POST", "/api/router/models/llama3%2Funinstall")]
    [InlineData("POST", "/api/router/vram/reclaim")]
    [InlineData("POST", "/api/router/fleet/unload")]
    [InlineData("POST", "/api/router/context/evaluate")]
    [InlineData("GET", "/monitor")]
    [InlineData("GET", "/monitor/api/state")]
    [InlineData("POST", "/monitor/reclaim-vram")]
    [InlineData("GET", "/api/tags")]
    [InlineData("GET", "/api/ps")]
    [InlineData("POST", "/api/chat")]
    [InlineData("GET", "/v1/models")]
    [InlineData("DELETE", "/api/models/unload")]
    [InlineData("POST", "/targets")]
    public void IsProtectedRoute_DefaultSet_ExcludesReadsRuntimeAndProxyPaths(string method, string path)
    {
        Assert.False(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must stay open in default mode");
    }

    [Theory]
    [InlineData("DELETE", "/api/router/config")]
    [InlineData("GET", "/api/router/targets")]
    [InlineData("PUT", "/api/router/targets")]
    [InlineData("DELETE", "/api/router/targets")]
    [InlineData("POST", "/api/router/targets/alpha")] // one segment: the reset-streak suffix is absent
    [InlineData("GET", "/api/router/targets/alpha")]
    [InlineData("GET", "/api/router/fleet/hardware/Peer")]
    [InlineData("DELETE", "/api/router/fleet/hardware/Peer")]
    [InlineData("GET", "/api/router/benchmark")]
    [InlineData("POST", "/api/router/benchmark/results")]
    [InlineData("GET", "/api/router/api-keys/{name}")]
    [InlineData("PUT", "/api/router/api-keys/name")]
    [InlineData("DELETE", "/api/router/api-keys/default/rotate")]
    [InlineData("GET", "/api/router/api-keys/default/rotate")]
    [InlineData("POST", "/api/router/api-keys/name")]
    [InlineData("POST", "/api/router/api-keys/name/sub")] // two segments: no single-segment match
    [InlineData("GET", "/api/router/targets/alpha/reset-streak")] // wrong method on the #95 template
    [InlineData("POST", "/api/router/targets/reset-streak")] // one segment: no two-segment match
    [InlineData("POST", "/api/router/targets/alpha/reset-streak/deeper")] // three segments: no two-segment match
    [InlineData("POST", "/api/router/fleet/reset-streak")] // wrong path (no -s)
    [InlineData("GET", "/api/router/fleet/reset-streaks")] // wrong method on the #95 fleet route
    [InlineData("DELETE", "/api/router/fleet/reset-streaks")] // wrong method on the #95 fleet route
    // Task #143: the probe template is POST-only; other methods and non-"probe" second
    // segments stay open (the single-segment PUT hardware rule is untouched).
    [InlineData("GET", "/api/router/fleet/hardware/Peer/probe")]
    [InlineData("PUT", "/api/router/fleet/hardware/Peer/probe")]
    [InlineData("DELETE", "/api/router/fleet/hardware/Peer/probe")]
    [InlineData("POST", "/api/router/fleet/hardware/Peer/reprobe")] // wrong two-segment suffix
    [InlineData("POST", "/api/router/fleet/hardware/probe")] // one segment: no two-segment match
    [InlineData("POST", "/api/router/fleet/hardware/Peer/probe/deeper")] // three segments: no two-segment match
    [InlineData("GET", "/api/router/unknown")]
    [InlineData("GET", "/api/router/admin/shutdown")] // wrong method on the admin route
    [InlineData("POST", "/api/router/admin/other")] // unknown path under the admin prefix
    [InlineData("POST", "/")]
    [InlineData("GET", "/")]
    public void IsProtectedRoute_WrongMethodOrUnknownPath_IsOpen(string method, string path)
    {
        Assert.False(ApiSecurityPolicy.IsProtectedRoute(method, path), $"{method} {path} must stay open");
    }

    [Theory]
    [InlineData(null, "/api/router/config")]
    [InlineData("GET", null)]
    [InlineData(null, null)]
    [InlineData("", "/api/router/config")]
    [InlineData("GET", "")]
    public void IsProtectedRoute_NullOrEmptyInputs_ReturnsFalse(string? method, string? path)
    {
        Assert.False(ApiSecurityPolicy.IsProtectedRoute(method, path));
    }
}
