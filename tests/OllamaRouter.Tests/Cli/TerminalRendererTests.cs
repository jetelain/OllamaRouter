using OllamaRouter.Endpoints;
using OllamaRouter.Cli.Rendering;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Cli;

public class TerminalMonitorRendererTests
{
    private static MonitorFleetTargetItem FleetItem(
        string name,
        string? url = null,
        bool enabled = true,
        string liveness = "Online",
        string? activeModel = null,
        int inFlightRequests = 0,
        string? hardwareProfile = null,
        string contextAllocation = "-")
    {
        // Location is derived from the URL (null URL / Cloud row -> "cloud"), mirroring what
        // BuildMonitorStateResponseAsync computes via TargetLocationClassifier.
        var location = url is null
            ? TargetLocationClassifier.ToWireValue(TargetLocation.Cloud)
            : TargetLocationClassifier.ToWireValue(TargetLocationClassifier.ClassifyUrl(url));
        return new MonitorFleetTargetItem(name, enabled, liveness, inFlightRequests, contextAllocation, location, url, activeModel, hardwareProfile);
    }

    private static MonitorStateResponse CreateSampleState(
        bool cloudEnabled = false,
        bool localEnabled = true,
        bool remoteEnabled = true,
        bool cloudEnabledTarget = true,
        string localLiveness = "Online",
        string remoteLiveness = "Online",
        int localInFlight = 0,
        int remoteInFlight = 0,
        string? localActiveModel = null,
        string? remoteActiveModel = null,
        string localContext = "-",
        string remoteContext = "-",
        string cloudContext = "-",
        int localFailureStreak = 0,
        string localCircuitState = "Closed",
        double? localCooldownRemainingSeconds = null,
        ActivityStatisticsTotals? todayLocal = null,
        ActivityStatisticsTotals? todayRemote = null,
        ActivityStatisticsTotals? todayCloud = null,
        ActivityStatisticsTotals? last7Local = null,
        ActivityStatisticsTotals? last7Remote = null,
        ActivityStatisticsTotals? last7Cloud = null,
        List<MonitorInProgressItem>? inProgress = null,
        List<MonitorRecentRequestItem>? recentRequests = null,
        MonitorCostStatus? cost = null,
        MonitorOverheadStatus? overhead = null)
    {
        var tl = todayLocal ?? new ActivityStatisticsTotals(0, 0, 0);
        var tr = todayRemote ?? new ActivityStatisticsTotals(0, 0, 0);
        var tc = todayCloud ?? new ActivityStatisticsTotals(0, 0, 0);
        var tTot = new ActivityStatisticsTotals(
            tl.Requests + tr.Requests + (cloudEnabled ? tc.Requests : 0),
            tl.InputTokens + tr.InputTokens + (cloudEnabled ? tc.InputTokens : 0),
            tl.OutputTokens + tr.OutputTokens + (cloudEnabled ? tc.OutputTokens : 0));

        var l7l = last7Local ?? new ActivityStatisticsTotals(0, 0, 0);
        var l7r = last7Remote ?? new ActivityStatisticsTotals(0, 0, 0);
        var l7c = last7Cloud ?? new ActivityStatisticsTotals(0, 0, 0);
        var l7Tot = new ActivityStatisticsTotals(
            l7l.Requests + l7r.Requests + (cloudEnabled ? l7c.Requests : 0),
            l7l.InputTokens + l7r.InputTokens + (cloudEnabled ? l7c.InputTokens : 0),
            l7l.OutputTokens + l7r.OutputTokens + (cloudEnabled ? l7c.OutputTokens : 0));

        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("Local", "http://localhost:11434", localEnabled, localLiveness, localActiveModel, localInFlight, "16gb", localContext)
                with
                {
                    // Task #95: optional failure-streak read model on the Local row (the
                    // 79-column test renders the streak warning sub-line through this).
                    FailureStreak = localFailureStreak,
                    CircuitState = localCircuitState,
                    CooldownRemainingSeconds = localCooldownRemainingSeconds
                },
            FleetItem("Remote", "http://192.168.1.2:11434", remoteEnabled, remoteLiveness, remoteActiveModel, remoteInFlight, "16gb", remoteContext)
        };
        // The Cloud pseudo-target is always present and always last.
        fleet.Add(FleetItem("Cloud", null, cloudEnabledTarget, cloudEnabled ? "Online" : "Offline", null, 0, null, cloudContext));

        return new MonitorStateResponse(
            cloudEnabled,
            fleet,
            new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Local"] = tl,
                    ["Remote"] = tr,
                    ["Cloud"] = tc,
                    ["total"] = tTot
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Local"] = l7l,
                    ["Remote"] = l7r,
                    ["Cloud"] = l7c,
                    ["total"] = l7Tot
                }),
            inProgress ?? [],
            recentRequests ?? [],
            cost,
            overhead);
    }

    [Fact]
    public void Render_FleetTable_HWColumnIsNineWide_SpeedFactorSuffixRendersIntact()
    {
        // The HW column is 9-wide (header + separator) and a hinted profile "16gb,2.0x"
        // (9 chars) renders intact without truncating or shifting the other columns.
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("Local", "http://127.0.0.1:11435", true, "Online", "qwen3:8b", 0, "16gb,2.0x", "-"),
            FleetItem("Remote", "http://192.168.1.2:11434", true, "Online", null, 0, "96gb", "-"),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Local"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Remote"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Local"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Remote"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);

        // Header + separator: HW column is 9-wide.
        var headerIndex = lines.Select((line, index) => (Line: line, Index: index))
            .First(x => x.Line.StartsWith("   Target") && x.Line.Contains("Liveness")).Index;
        var header = lines[headerIndex];
        Assert.Contains("HW        Active Model", header);
        var separator = lines[headerIndex + 1];
        Assert.Contains("─────────", separator);

        // Local row: the full "16gb,2.0x" profile renders intact (no "…" truncation),
        // and the Active Model column follows at the widened (9-char) HW offset.
        var localRow = lines.Single(l => l.Contains("Local"));
        Assert.Contains("16gb,2.0x", localRow);
        Assert.DoesNotContain("…", localRow);
        Assert.Contains("qwen3:8b", localRow);

        // Remote row: plain profile still fits the 9-wide column.
        var remoteRow = lines.Single(l => l.Contains("Remote"));
        Assert.Contains("96gb", remoteRow);

        // Cloud row: null profile renders "-".
        var cloudRow = lines.Single(l => l.Contains("Cloud") && !l.Contains("Cloud:"));
        Assert.Contains("-", cloudRow);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_FleetTable_PreloadLegendLineAndKeepAliveTokenInActiveModelCell(bool enableAnsi)
    {
        // Task #45: (1) ONE gray legend line sits DIRECTLY under the FLEET header explaining the
        // keep-alive convention; (2) the CONFIGURED keep-alive token lives INSIDE the existing
        // 23-wide Active Model cell (no new column): -1 → '∞', 900 → '15m', 7200 → '2h'; the
        // model name is truncated so name + " " + token fits 23 display columns; the Cloud row
        // (null policy) renders its cell unchanged (no token).
        var fleet = new List<MonitorFleetTargetItem>
        {
            new("Desktop", true, "Online", 0, "-", "local", "http://127.0.0.1:11435", "llama3:8b", "16gb", KeepAliveSeconds: 900),
            new("Server", true, "Online", 1, "-", "remote", "http://192.168.1.10:11434", "qwen3.8:27b", "96gb", KeepAliveSeconds: -1),
            new("Verbose", true, "Online", 0, "-", "local", "http://127.0.0.1:11436", "very-long-model-name:latest-tag", "8gb", KeepAliveSeconds: 7200),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-") // null policy → no token
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: enableAnsi);
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);

        // (1) The legend line is directly under the FLEET header and under the 79-column budget.
        var fleetHeaderIdx = Array.FindIndex(lines, l => l.Contains("FLEET"));
        Assert.True(fleetHeaderIdx >= 0);
        var legend = lines[fleetHeaderIdx + 1];
        Assert.Contains("preload: cloud/server=∞ (forever) · desktop=15m · other=router default", legend);
        Assert.True(TerminalMonitorRenderer.GetDisplayWidth(legend) <= 79);

        // (2) Per-row tokens inside the Active Model cell.
        var localRow = lines.Single(l => l.Contains("llama3:8b"));
        Assert.Contains("llama3:8b 15m", localRow);
        var serverRow = lines.Single(l => l.Contains("qwen3.8:27b"));
        Assert.Contains("qwen3.8:27b ∞", serverRow);

        // Long name + token: the name is truncated so the whole cell stays 23 display columns.
        var verboseRow = lines.Single(l => l.Contains("Verbose"));
        Assert.Contains("2h", verboseRow);
        Assert.Contains("…", verboseRow); // truncated
        var activeModelCellStart = verboseRow.IndexOf("very-long-model-nam", StringComparison.Ordinal);
        Assert.True(activeModelCellStart >= 0);

        // Cloud (null policy): the cell is unchanged — no keep-alive token at all.
        var cloudRow = lines.Single(l => l.Contains("Cloud") && !l.Contains("Cloud:"));
        Assert.DoesNotContain("∞", cloudRow);
        Assert.DoesNotContain("15m", cloudRow);
        Assert.DoesNotContain("2h", cloudRow);

        // No width regression: EVERY line stays within the 79-column budget.
        foreach (var line in lines)
        {
            Assert.True(TerminalMonitorRenderer.GetDisplayWidth(line) <= 79, $"Line exceeded 79 columns: '{line}'");
        }
    }

    [Fact]
    public void Render_FleetTable_CtxColumn_ValuesOverSixteenCharsTruncateWithEllipsis()
    {
        // The Ctx column is 16-wide: a ContextAllocation over 16 display chars truncates to
        // 15 chars + "…"; a compact daemon-reported value like "128k" renders intact.
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("verbose", "http://192.168.1.10:11434", true, "Online", "model:latest", 0, "16gb", "12345678901234567"),
            FleetItem("compact", "http://192.168.1.11:11434", true, "Online", "model:latest", 0, "16gb", "128k")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: false,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);

        var verboseRow = lines.Single(l => l.Contains("verbose"));
        Assert.Contains("123456789012345…", verboseRow);

        var compactRow = lines.Single(l => l.Contains("compact"));
        Assert.Contains("128k", compactRow);
        Assert.DoesNotContain("…", compactRow);
    }

    private static MonitorCostStatus Cost(double savings, double cloudCost, params (string Name, double Savings)[] perTarget)
    {
        return new MonitorCostStatus(
            "$",
            savings,
            cloudCost,
            perTarget.ToDictionary(pair => pair.Name, pair => pair.Savings, StringComparer.OrdinalIgnoreCase),
            0.0,
            perTarget.ToDictionary(pair => pair.Name, _ => 0.0, StringComparer.OrdinalIgnoreCase));
    }

    private static MonitorCostStatus CostWithElectricity(double savings, double cloudCost, double electricity, params (string Name, double Savings)[] perTarget)
    {
        return new MonitorCostStatus(
            "$",
            savings,
            cloudCost,
            perTarget.ToDictionary(pair => pair.Name, pair => pair.Savings, StringComparer.OrdinalIgnoreCase),
            electricity,
            perTarget.ToDictionary(pair => pair.Name, _ => electricity, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Render_IdleState_ContainsTitleAndMonitorLinkAndTargetStatuses()
    {
        var state = CreateSampleState();
        var monitorUrl = "http://localhost:11434/monitor";

        var output = TerminalMonitorRenderer.Render(state, monitorUrl, enableAnsi: false);

        Assert.Contains("Ollama Router - Activity Monitor", output);
        // Task #100: the footer links the /monitor/api JSON endpoint (the /monitor HTML page
        // moved out of the server) and advertises the detached TUI hotkey legend.
        Assert.Contains("Monitor API:", output);
        Assert.Contains("q quit", output);
        Assert.Contains("1-9 toggle", output);
        Assert.Contains("FLEET", output);
        Assert.Contains("\u25CF Online", output);
        Assert.Contains("No request in progress", output);
        Assert.Contains("No recent requests", output);
        Assert.Contains("No token activity in the last 7 days", output);

        // Verify NO overhead recommendation (the TUI renders hotkeys, not HTML buttons).
        Assert.DoesNotContain("checkbox", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Overhead factor", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TokenEstimationOverheadFactor", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Render_FleetTable_RendersDisabledOfflineAndLivenessStates()
    {
        var state = CreateSampleState(
            cloudEnabled: true,
            localEnabled: true,
            remoteEnabled: true,
            remoteLiveness: "Offline",
            localLiveness: "Probing",
            cloudEnabledTarget: false);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        Assert.Contains("FLEET", output);
        Assert.Contains("\u25CF Disabled", output); // Cloud row is disabled
        Assert.Contains("\u25CF Offline", output);
        Assert.Contains("\u25CF Probing", output);
    }

    [Fact]
    public void Render_ThreeTargetFleet_WithOneOffline_ShowsAllRowsWithLivenessAndInFlight()
    {
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("desktop", "http://192.168.1.10:11434", true, "Online", "llama3.2:latest", 2, "16gb", "128k"),
            FleetItem("laptop", "http://192.168.1.11:11434", true, "Offline", null, 0, null, "-"),
            FleetItem("server1", "http://192.168.1.12:11434", true, "Probing", "qwen3:8b", 1, "96gb", "33k"),
            FleetItem("Cloud", null, true, "Offline", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: false,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["desktop"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["laptop"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["server1"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["desktop"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["laptop"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["server1"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        // All three configured targets plus the Cloud row are rendered.
        Assert.Contains("desktop", output);
        Assert.Contains("laptop", output);
        Assert.Contains("server1", output);
        Assert.Contains("Cloud", output);

        // Liveness badges per row.
        Assert.Contains("\u25CF Online", output);
        Assert.Contains("\u25CF Offline", output);
        Assert.Contains("\u25CF Probing", output);

        // In-flight counts, hardware profiles, models and daemon-reported context sizes.
        Assert.Contains("llama3.2:latest", output);
        Assert.Contains("qwen3:8b", output);
        Assert.Contains("16gb", output);
        Assert.Contains("96gb", output);
        Assert.Contains("128k", output);
        Assert.Contains("33k", output);

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        // Fleet data rows carry the '●' liveness badge (the preload legend row under the FLEET
        // header also mentions "desktop" and must not match the row locators).
        var desktopRow = lines.Single(l => l.Contains("desktop") && l.Contains("\u25CF"));
        var laptopRow = lines.Single(l => l.Contains("laptop") && l.Contains("\u25CF"));
        var server1Row = lines.Single(l => l.Contains("server1") && l.Contains("\u25CF"));
        var cloudRow = lines.Single(l => l.Contains("Cloud") && !l.Contains("Cloud:") && l.Contains("\u25CF"));

        // desktop: online, 2 in-flight, 16gb, daemon-reported 128k context.
        Assert.Contains("\u25CF Online", desktopRow);
        Assert.Contains(" 2 ", " " + desktopRow.TrimEnd() + " ");
        Assert.Contains("16gb", desktopRow);
        Assert.Contains("128k", desktopRow);

        // laptop: offline, 0 in-flight, no hardware profile, no loaded model.
        Assert.Contains("\u25CF Offline", laptopRow);
        Assert.EndsWith("0 -", laptopRow.TrimEnd());
        Assert.DoesNotContain("●", laptopRow.Replace("\u25CF Offline", ""));

        // server1: probing, 1 in-flight, 96gb, daemon-reported 33k context.
        Assert.Contains("\u25CF Probing", server1Row);
        Assert.Contains("96gb", server1Row);
        Assert.Contains("33k", server1Row);

        // Cloud row: offline (cloud disabled), no models, "-" context.
        Assert.Contains("\u25CF Offline", cloudRow);
        Assert.DoesNotContain("baseline", cloudRow, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Render_StatisticsTotals_SumOfPerTargetRowsMatchesTotalRow()
    {
        var state = CreateSampleState(
            cloudEnabled: true,
            todayLocal: new ActivityStatisticsTotals(5, 12500, 3200),
            todayRemote: new ActivityStatisticsTotals(2, 45000, 15000),
            todayCloud: new ActivityStatisticsTotals(1, 100000, 5000),
            last7Local: new ActivityStatisticsTotals(50, 1250000, 320000),
            last7Remote: new ActivityStatisticsTotals(20, 4500000, 1500000),
            last7Cloud: new ActivityStatisticsTotals(5, 500000, 100000));

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", consoleHeight: 35, enableAnsi: false);

        Assert.Contains("STATISTICS", output);
        Assert.Contains("Total", output);

        // The "total" row values equal the sums of the per-target rows.
        var todayTotals = new ActivityStatisticsTotals(8, 157500, 23200);
        var last7Totals = new ActivityStatisticsTotals(75, 6250000, 1920000);
        Assert.Contains(TerminalMonitorRenderer.FormatNumber(todayTotals.Requests), output);
        Assert.Contains(TerminalMonitorRenderer.FormatTokens(todayTotals.InputTokens), output);
        Assert.Contains(TerminalMonitorRenderer.FormatTokens(todayTotals.OutputTokens), output);
        Assert.Contains(TerminalMonitorRenderer.FormatNumber(last7Totals.Requests), output);
        Assert.Contains(TerminalMonitorRenderer.FormatTokens(last7Totals.InputTokens), output);
        Assert.Contains(TerminalMonitorRenderer.FormatTokens(last7Totals.OutputTokens), output);

        Assert.Contains("USAGE RATIO (last 7 days)", output);
        Assert.Contains("Total tokens:", output);
        Assert.Contains("Local:", output);
        Assert.Contains("Remote:", output);
        Assert.Contains("Cloud:", output);
    }

    [Fact]
    public void Render_WithCost_RendersPerTargetSavingsLinesThatSumToTotal()
    {
        var cost = Cost(
            15.75,
            0.45,
            ("Local", 12.30),
            ("Remote", 3.45));
        var state = CreateSampleState(cloudEnabled: true, cost: cost);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        Assert.Contains("COST & SAVINGS (last 7 days)", output);
        Assert.Contains("Savings: ~$15.75", output);
        Assert.Contains("Cloud: ~$0.45", output);

        // Per-target savings lines render for each non-Cloud target.
        Assert.Contains("Local: ~$12.30", output);
        Assert.Contains("Remote: ~$3.45", output);

        // The per-target values sum to the rendered total.
        var perTargetSum = cost.PerTargetSavings.Values.Sum();
        Assert.Equal(cost.EstimatedSavings, perTargetSum, 4);
    }

    [Fact]
    public void Render_WithoutCost_OmitsCostSection()
    {
        var state = CreateSampleState(cost: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        Assert.DoesNotContain("COST & SAVINGS", output);
    }

    [Fact]
    public void Render_WithCost_RendersElectricityLineBelowCostLine()
    {
        // Task #84: the cost section gains the ⚡ electricity readout (the savings figure is
        // already NET of it), rendered directly below the main cost line whenever a cost
        // status exists.
        var cost = CostWithElectricity(15.25, 0.45, 0.50, ("Local", 12.30), ("Remote", 3.45));
        var state = CreateSampleState(cloudEnabled: true, cost: cost);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        Assert.Contains("Savings: ~$15.25", output);
        Assert.Contains("⚡ Electricity: ~$0.50", output);

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        var costLineIndex = Array.IndexOf(lines, lines.Single(line => line.Contains("Savings: ~$15.25")));
        var electricityLineIndex = Array.IndexOf(lines, lines.Single(line => line.Contains("Electricity: ~$0.50")));
        Assert.Equal(costLineIndex + 1, electricityLineIndex); // part of the cost section, right below the cost line
    }

    [Fact]
    public void Render_WithZeroElectricity_StillRendersElectricityLine()
    {
        var cost = Cost(15.75, 0.45, ("Local", 12.30), ("Remote", 3.45));
        var state = CreateSampleState(cloudEnabled: false, cost: cost);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        Assert.Contains("⚡ Electricity: ~$0.00", output);
    }

    [Fact]
    public void Render_InProgressAndRecentRequests_RendersRowsProperly()
    {
        var now = DateTimeOffset.UtcNow;
        var inProgress = new List<MonitorInProgressItem>
        {
            new("Local", "Qwen3.8-27B", 3500, 2400.0)
        };

        var recent = new List<MonitorRecentRequestItem>
        {
            new(now.AddSeconds(-10), "Local", "Qwen3.8-27B", 3500, 3600, 250, 1850.0, 200, true),
            new(now.AddSeconds(-30), "Remote", "llama3", 15000, null, null, 5000.0, 500, false)
        };

        var state = CreateSampleState(inProgress: inProgress, recentRequests: recent);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", consoleHeight: 30, enableAnsi: false);

        Assert.Contains("IN PROGRESS", output);
        Assert.Contains("Qwen3.8-27B", output);
        Assert.Contains("2.4s", output);

        Assert.Contains("RECENT REQUESTS", output);
        Assert.Contains("3.5k / 3.6k", output);
        Assert.Contains("1.9s", output);
        Assert.Contains("500", output);
    }

    [Theory]
    [InlineData(null, "-")]
    [InlineData(0, "0")]
    [InlineData(450, "450")]
    [InlineData(1500, "1.5k")]
    [InlineData(25000, "25.0k")]
    [InlineData(1250000, "1.3M")]
    public void FormatTokens_ReturnsExpectedRepresentation(int? tokens, string expected)
    {
        var actual = TerminalMonitorRenderer.FormatTokens(tokens);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(42, "42")]
    [InlineData(1234, "1 234")]
    [InlineData(1000000, "1 000 000")]
    public void FormatNumber_ReturnsExpectedRepresentation(long number, string expected)
    {
        var actual = TerminalMonitorRenderer.FormatNumber(number);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(0.0, "$", "$0.00")]
    [InlineData(0.0052, "$", "$0.0052")]
    [InlineData(12.345, "$", "$12.35")]
    [InlineData(10.0, "€", "€10.00")]
    public void FormatCost_ReturnsExpectedRepresentation(double amount, string currency, string expected)
    {
        var actual = TerminalMonitorRenderer.FormatCost(amount, currency);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PadRightDisplay_WithEmojisAndAscii_AlignsToSameDisplayWidth()
    {
        Assert.Equal(2, TerminalMonitorRenderer.GetDisplayWidth("\uD83D\uDDA5️"));
        Assert.Equal(2, TerminalMonitorRenderer.GetDisplayWidth("\uD83D\uDCE1"));
        Assert.Equal(2, TerminalMonitorRenderer.GetDisplayWidth("☁️"));

        Assert.Equal(8, TerminalMonitorRenderer.GetDisplayWidth("\uD83D\uDDA5️ Local"));
        Assert.Equal(9, TerminalMonitorRenderer.GetDisplayWidth("\uD83D\uDCE1 Remote"));
        Assert.Equal(8, TerminalMonitorRenderer.GetDisplayWidth("☁️ Cloud"));

        var local = TerminalMonitorRenderer.PadRightDisplay("\uD83D\uDDA5️ Local", 13);
        var remote = TerminalMonitorRenderer.PadRightDisplay("\uD83D\uDCE1 Remote", 13);
        var cloud = TerminalMonitorRenderer.PadRightDisplay("☁️ Cloud", 13);
        var total = TerminalMonitorRenderer.PadRightDisplay("Total", 13);

        Assert.Equal(13, TerminalMonitorRenderer.GetDisplayWidth(local));
        Assert.Equal(13, TerminalMonitorRenderer.GetDisplayWidth(remote));
        Assert.Equal(13, TerminalMonitorRenderer.GetDisplayWidth(cloud));
        Assert.Equal(13, TerminalMonitorRenderer.GetDisplayWidth(total));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_AllLines_NeverExceed79DisplayColumns(bool enableAnsi)
    {
        var now = DateTimeOffset.UtcNow;
        var inProgress = new List<MonitorInProgressItem>
        {
            new("Local", "qwen2.5-coder:32b-instruct-q4_K_M", 3500, 2400.0),
            new("Remote", "deepseek-r1:70b-llama-distill", 12000, 45000.0),
            new("Cloud", "gpt-4o-mini", 150, 800.0)
        };

        var recent = new List<MonitorRecentRequestItem>
        {
            new(now.AddSeconds(-5), "Local", "qwen2.5-coder:32b-instruct-q4_K_M", 3500, 3600, 250, 1850.0, 200, true),
            new(now.AddSeconds(-15), "Remote", "deepseek-r1:70b", 12000, 12000, 1500, 12500.0, 200, true),
            new(now.AddSeconds(-30), "Cloud", "gpt-4o-mini", 500, 520, 80, 750.0, 500, false)
        };

        var cost = Cost(
            123.45,
            12.34,
            ("Local", 89.01),
            ("Remote", 34.44));

        var state = CreateSampleState(
            cloudEnabled: true,
            localEnabled: true,
            remoteEnabled: false,
            remoteLiveness: "Offline",
            localInFlight: 2,
            remoteInFlight: 0,
            localActiveModel: "qwen2.5-coder:32b-instruct-q4_K_M",
            localContext: "262k",
            remoteContext: "33k",
            // Task #95: an active failure streak on the Local row — the widest realistic
            // sub-line ("   ⚠ Streak 99 · Cooldown 99999s") must still fit the 79-column budget.
            localFailureStreak: 99,
            localCircuitState: "Cooldown",
            localCooldownRemainingSeconds: 99999.0,
            todayLocal: new ActivityStatisticsTotals(120, 450000, 120000),
            todayRemote: new ActivityStatisticsTotals(80, 890000, 340000),
            todayCloud: new ActivityStatisticsTotals(15, 230000, 45000),
            last7Local: new ActivityStatisticsTotals(1200, 4500000, 1200000),
            last7Remote: new ActivityStatisticsTotals(800, 8900000, 3400000),
            last7Cloud: new ActivityStatisticsTotals(150, 2300000, 450000),
            inProgress: inProgress,
            recentRequests: recent,
            cost: cost);

        var monitorUrl = "http://localhost:11434/monitor";
        var rendered = TerminalMonitorRenderer.Render(state, monitorUrl, consoleWidth: 80, consoleHeight: 40, enableAnsi: enableAnsi);

        var lines = rendered.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            var width = TerminalMonitorRenderer.GetDisplayWidth(line);
            Assert.True(width <= 79, $"Line exceeded 79 columns ({width} cols): '{line}'");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_LargeFleet_WithLongNames_NeverExceeds79Columns(bool enableAnsi)
    {
        // 5 configured targets (with long names and long models) + Cloud; long values truncate.
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("workstation-primary", "http://192.168.1.10:11434", true, "Online", "llama-3.2-70b-instruct-fp8-tensorrt", 3, "16gb", "262k"),
            FleetItem("laptop", "http://192.168.1.11:11434", false, "Probing", null, 0, null, "-"),
            FleetItem("server-rack-one", "http://192.168.1.12:11434", true, "Online", "qwen3:8b", 1, "96gb", "184k"),
            FleetItem("mac-mini-studio", "http://192.168.1.13:11434", true, "Offline", null, 0, "16384 MB", "-"),
            FleetIndexItem(5),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: Cost(1.5, 0.25, ("workstation-primary", 1.25), ("server-rack-one", 0.25)),
            Overhead: null);

        var rendered = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", consoleWidth: 80, consoleHeight: 30, enableAnsi: enableAnsi);

        var lines = rendered.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            var width = TerminalMonitorRenderer.GetDisplayWidth(line);
            Assert.True(width <= 79, $"Line exceeded 79 columns ({width} cols): '{line}'");
        }
    }

    private static MonitorFleetTargetItem FleetIndexItem(int index)
    {
        // A sixth-ish oddball name beyond the truncation budget.
        return FleetItem($"extra-target-node-{index}-very-long-name", "http://192.168.1.14:11434", true, "Online", null, 0, null, "-");
    }

    // ------------------------------------------------------------------
    //  Task #95 — failure-streak warning sub-line in the fleet table
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    //  Task #204: the compact height-gated "AGENT WALLETS" section
    // ------------------------------------------------------------------

    private static MonitorStateResponse WalletState(params MonitorAgentWalletRow[] wallets) =>
        CreateSampleState() with { Wallets = wallets.Length > 0 ? wallets : null };

    private static MonitorAgentWalletRow WalletRow(
        string agentId,
        string status,
        double? remaining = null,
        double? globalLimit = null,
        double? windowLimit = null,
        int? windowDays = null,
        double cloudSpend = 0.0) =>
        new(agentId, status, "warn", globalLimit, windowLimit, windowDays, cloudSpend, remaining);

    private static string[] RenderLines(MonitorStateResponse state, int width = 80, int height = 45, bool enableAnsi = false) =>
        TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", width, height, enableAnsi)
            .Split(["\r\n", "\n"], StringSplitOptions.None);

    [Fact]
    public void Render_NoWalletBlock_EmitsNoWalletSection()
    {
        var output = string.Join("\n", RenderLines(WalletState()));
        Assert.DoesNotContain("AGENT WALLETS", output);
    }

    [Fact]
    public void Render_Wallets_BlockedWarnOkOrder_RemainingAscending_Cap6Rows()
    {
        var state = WalletState(
            WalletRow("agent-ok", "ok", remaining: 5.0, globalLimit: 10.0),
            WalletRow("agent-blocked", "blocked", remaining: 0.0, globalLimit: 1.0),
            WalletRow("agent-warn", "warn", remaining: 2.0, windowLimit: 3.0, windowDays: 7),
            WalletRow("agent-ok-2", "ok", remaining: 1.5, globalLimit: 2.0),
            WalletRow("agent-ok-3", "ok", remaining: null), // no caps → last within "ok"
            WalletRow("agent-warn-2", "warn", remaining: 0.5),
            WalletRow("agent-blocked-2", "blocked", remaining: 0.25));

        var lines = RenderLines(state);
        var section = lines.SkipWhile(l => !l.Contains("AGENT WALLETS")).Skip(1)
            .TakeWhile(l => !l.TrimStart().StartsWith("IN PROGRESS", StringComparison.Ordinal))
            .ToList();

        // The section is capped at 6 agent rows (7 rows exist; the no-caps "ok" row with the
        // LAST ordering slot is dropped).
        var rows = section.Where(l => l.TrimStart().Length > 0).ToList();
        Assert.Equal(6, rows.Count);

        // Ordering: blocked first, then warn, then ok; within a status remaining ascending
        // (null = no caps last).
        Assert.Contains("agent-blocked", rows[0]);
        Assert.Contains("agent-blocked-2", rows[1]);
        Assert.Contains("agent-warn-2", rows[2]);
        Assert.Contains("agent-warn", rows[3]);
        Assert.Contains("agent-ok-2", rows[4]);
        Assert.Contains("agent-ok", rows[5]);

        // The cap hint + remaining render on the rows (USD literals, $-domain).
        Assert.Contains("$0.00 left", rows[0]);
        Assert.Contains("(cap $1.00)", rows[0]);
        Assert.Contains("$2.00 left", rows[3]);
        Assert.Contains("(cap $3.00/7d)", rows[3]);

        // Every wallet-section line stays within the 79-column display budget.
        foreach (var line in lines.Where(l => section.Contains(l)))
        {
            Assert.True(TerminalMonitorRenderer.GetDisplayWidth(line) <= 79,
                $"wallet line exceeds the width budget: '{line}'");
        }
    }

    [Fact]
    public void Render_Wallets_ShortTerminal_SkipsTheSection_AndAnsiGlyphsOnlyWhenEnabled()
    {
        var state = WalletState(WalletRow("agent-blocked", "blocked", remaining: 0.0, globalLimit: 1.0));

        // height <= 24 → the section is dropped entirely ("when space permits").
        Assert.DoesNotContain("AGENT WALLETS", string.Join("\n", RenderLines(state, height: 24)));
        Assert.Contains("AGENT WALLETS", string.Join("\n", RenderLines(state, height: 25)));

        // The status glyph/badge carries ANSI color ONLY when ANSI is enabled.
        var ansi = string.Join("\n", RenderLines(state, enableAnsi: true));
        Assert.Contains("\x1b[91m\u25cf BLOCKED", ansi);
        var plain = string.Join("\n", RenderLines(state, enableAnsi: false));
        Assert.DoesNotContain("\x1b[", plain.Split('\n').First(l => l.Contains("\u25cf BLOCKED")));
        Assert.Contains("\u25cf BLOCKED", plain);
    }

    [Fact]
    public void Render_Wallets_LongAgentId_TruncatesWithinWidthBudget()
    {
        var state = WalletState(WalletRow("agent-" + new string('x', 80), "blocked", remaining: 0.0));
        var lines = RenderLines(state);
        foreach (var line in lines.Where(l => l.Contains('\u25cf'))) // only the wallet rows carry the ● badge
        {
            Assert.True(TerminalMonitorRenderer.GetDisplayWidth(line) <= 79, $"'{line}'");
        }

        Assert.Contains("…", string.Join("\n", lines)); // the long id is ellipsis-truncated
    }

    private static MonitorStateResponse StreakFleetState()
    {
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("Local", "http://localhost:11434", true, "Online", null, 0, "16gb", "-")
                with { FailureStreak = 4, CircuitState = "Cooldown", CooldownRemainingSeconds = 42.3 },
            FleetItem("Remote", "http://192.168.1.2:11434", true, "Offline", null, 0, "96gb", "-")
                with { FailureStreak = 5, CircuitState = "HalfOpen" },
            FleetItem("Laptop", "http://192.168.1.3:11435", true, "Online", null, 0, "8gb", "-")
                with { FailureStreak = 2, CircuitState = "Closed" }, // below the threshold (3)
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-") // clean row: no sub-line
        };

        return new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_Fleet_FailureStreakSubLine_RendersForActiveStreaks_WithTheExactWording(bool enableAnsi)
    {
        var rendered = TerminalMonitorRenderer.Render(StreakFleetState(), "http://localhost:11434/monitor", 80, 24, enableAnsi);

        // Cooldown: rounded remaining seconds (42.3 → 42s).
        Assert.Contains("⚠ Streak 4 · Cooldown 42s", rendered);
        // HalfOpen: no seconds segment.
        Assert.Contains("⚠ Streak 5 · HalfOpen", rendered);
        // Below the threshold (streak > 0, Closed): streak only.
        Assert.Contains("⚠ Streak 2", rendered);

        // The sub-lines are indented by 3 spaces (they live under the target row, not inside
        // the table; the ANSI color code follows the indent when enableAnsi).
        var lines = rendered.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (var line in lines.Where(line => line.Contains("⚠ Streak", StringComparison.Ordinal)))
        {
            Assert.StartsWith("   ", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Render_Fleet_FailureStreakSubLine_CooldownIsBrightRed_OthersAreBrightYellow_WithAnsi()
    {
        var rendered = TerminalMonitorRenderer.Render(StreakFleetState(), "http://localhost:11434/monitor", 80, 24, enableAnsi: true);
        var lines = rendered.Split(["\r\n", "\n"], StringSplitOptions.None);

        var cooldownLine = lines.Single(line => line.Contains("⚠ Streak 4", StringComparison.Ordinal));
        Assert.Contains("\x1b[91m", cooldownLine, StringComparison.Ordinal); // BrightRed

        foreach (var line in lines.Where(line => line.Contains("⚠ Streak 5", StringComparison.Ordinal) || line.Contains("⚠ Streak 2", StringComparison.Ordinal)))
        {
            Assert.Contains("\x1b[93m", line, StringComparison.Ordinal); // BrightYellow
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Render_Fleet_CleanFleet_NeverRendersAFailureStreakSubLine(bool enableAnsi)
    {
        var state = CreateSampleState(cloudEnabled: true); // default: streak 0 / "Closed" everywhere
        var rendered = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", 80, 24, enableAnsi);
        Assert.DoesNotContain("⚠", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_FleetNamedTarget_DisplaysLocationIconFromUrl()
    {
        var stats = new MonitorStatisticsStatus(
            new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
            {
                ["desktop"] = new ActivityStatisticsTotals(1, 100, 50),
                ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                ["total"] = new ActivityStatisticsTotals(1, 100, 50)
            },
            new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
            {
                ["desktop"] = new ActivityStatisticsTotals(1, 100, 50),
                ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                ["total"] = new ActivityStatisticsTotals(1, 100, 50)
            });

        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("desktop", "http://192.168.1.5:11434", true, "Online"),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: stats,
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);

        // The fleet row shows the LOCATION icon: 192.168.1.5 is an RFC 1918 LAN address,
        // so "desktop" now renders with the remote (📡) icon (the visible fix for the
        // old name-keyed lookup that only fired for targets literally named local/remote/cloud).
        var desktopRow = output.Split(['\n'], StringSplitOptions.None).Single(l => l.Contains("desktop") && l.Contains("\u25CF"));
        Assert.Contains("\u25CF Online", desktopRow);
        Assert.Contains("\uD83D\uDCE1 desktop", desktopRow, StringComparison.Ordinal);
        Assert.DoesNotContain("\uD83D\uDDA5\uFE0F desktop", desktopRow, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_FleetTargets_LocationIconsByLocationNotName()
    {
        // A target NAMED "remote" at a public URL renders the Cloud icon (location wins over name),
        // a loopback target renders the Local icon, and the Cloud row renders the Cloud icon.
        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("remote", "http://example.com:11434", true, "Online"),
            FleetItem("Local", "http://127.0.0.1:11434", true, "Online"),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: new MonitorStatisticsStatus(
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                },
                new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["total"] = new ActivityStatisticsTotals(0, 0, 0)
                }),
            InProgress: [],
            Requests: [],
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", enableAnsi: false);
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None).Where(l => l.Contains("\u25CF")).ToList();

        var remoteNamedRow = lines.Single(l => l.Contains("remote"));
        Assert.Contains("\u2601\uFE0F remote", remoteNamedRow, StringComparison.Ordinal); // location (cloud URL) wins over the name

        var localRow = lines.Single(l => l.Contains("Local"));
        Assert.Contains("\uD83D\uDDA5\uFE0F Local", localRow, StringComparison.Ordinal);

        var cloudRow = lines.Single(l => l.Contains("Cloud") && !l.Contains("Cloud:"));
        Assert.Contains("\u2601\uFE0F Cloud", cloudRow, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_NameKeyedRows_ResolveIconFromFleet_UnknownNamesFallBackToPlainName()
    {
        // Statistics/in-progress/recent rows carry only the target NAME; the renderer resolves
        // the icon from the fleet ("desktop" @ 192.168.1.5 -> Remote 📡) and keeps a plain,
        // uncolored name for a statistics key that is not in the fleet ("ghost").
        var stats = new MonitorStatisticsStatus(
            new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
            {
                ["desktop"] = new ActivityStatisticsTotals(1, 100, 50),
                ["ghost"] = new ActivityStatisticsTotals(1, 25, 10),
                ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                ["total"] = new ActivityStatisticsTotals(2, 125, 60)
            },
            new Dictionary<string, ActivityStatisticsTotals>(StringComparer.OrdinalIgnoreCase)
            {
                ["desktop"] = new ActivityStatisticsTotals(1, 100, 50),
                ["ghost"] = new ActivityStatisticsTotals(1, 25, 10),
                ["Cloud"] = new ActivityStatisticsTotals(0, 0, 0),
                ["total"] = new ActivityStatisticsTotals(2, 125, 60)
            });

        var now = DateTimeOffset.UtcNow;
        var inProgress = new List<MonitorInProgressItem>
        {
            new("desktop", "llama3", 1000, 1000.0)
        };
        var recent = new List<MonitorRecentRequestItem>
        {
            new(now, "desktop", "llama3", 1000, 1000, 100, 1000.0, 200, true)
        };

        var fleet = new List<MonitorFleetTargetItem>
        {
            FleetItem("desktop", "http://192.168.1.5:11434", true, "Online"),
            FleetItem("Cloud", null, true, "Online", null, 0, null, "-")
        };

        var state = new MonitorStateResponse(
            CloudEnabled: true,
            Fleet: fleet,
            Statistics: stats,
            InProgress: inProgress,
            Requests: recent,
            Cost: null,
            Overhead: null);

        var output = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", consoleHeight: 35, enableAnsi: false);

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);

        // In-progress row for the fleet name shows the looked-up remote icon.
        var inProgressIdx = Array.FindIndex(lines, l => l.Contains("IN PROGRESS"));
        Assert.True(inProgressIdx >= 0);
        var inProgressRow = lines[inProgressIdx + 3];
        Assert.Contains("\uD83D\uDCE1 desktop", inProgressRow, StringComparison.Ordinal);

        // Recent-request row for the fleet name also shows the looked-up remote icon.
        var recentIdx = Array.FindIndex(lines, l => l.Contains("RECENT REQUESTS"));
        Assert.True(recentIdx >= 0);
        var recentRow = lines[recentIdx + 3];
        Assert.Contains("\uD83D\uDCE1 desktop", recentRow, StringComparison.Ordinal);

        // Statistics rows: fleet name gets the remote icon; the unknown "ghost" key stays plain.
        var statsDesktopRow = lines.Single(l => l.Contains("│ ") && l.Contains("desktop"));
        Assert.Contains("\uD83D\uDCE1 desktop", statsDesktopRow, StringComparison.Ordinal);
        var statsGhostRow = lines.Single(l => l.Contains("│ ") && l.Contains("ghost"));
        Assert.DoesNotContain("\uD83D\uDCE1", statsGhostRow);
        Assert.DoesNotContain("\uD83D\uDDA5", statsGhostRow);
        Assert.DoesNotContain("\u2601", statsGhostRow);
    }

    [Fact]
    public void Render_RecentRequestsAndInProgress_ColumnsAlignWithDividers()
    {
        var now = DateTimeOffset.UtcNow;
        var inProgress = new List<MonitorInProgressItem>
        {
            new("Local", "model-local", 1000, 1000.0),
            new("Remote", "model-remote", 2000, 2000.0),
            new("Cloud", "model-cloud", 3000, 3000.0)
        };
        var recent = new List<MonitorRecentRequestItem>
        {
            new(now, "Local", "model-local", 1000, 1000, 100, 1000.0, 200, true),
            new(now, "Remote", "model-remote", 2000, 2000, 200, 2000.0, 200, true),
            new(now, "Cloud", "model-cloud", 3000, 3000, 300, 3000.0, 200, true)
        };
        var state = CreateSampleState(cloudEnabled: true, inProgress: inProgress, recentRequests: recent);
        var rendered = TerminalMonitorRenderer.Render(state, "http://localhost:11434/monitor", consoleHeight: 40, enableAnsi: false);
        var lines = rendered.Split(["\r\n", "\n"], StringSplitOptions.None);

        // Find IN PROGRESS divider and rows
        var inProgDividerIdx = Array.FindIndex(lines, l => l.Contains("─────────── ────────────────────────────────────────"));
        Assert.True(inProgDividerIdx >= 0);
        var inProgHeader = lines[inProgDividerIdx - 1];
        var inProgDivider = lines[inProgDividerIdx];
        Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(inProgHeader));
        Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(inProgDivider));
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(lines[inProgDividerIdx + i]));
        }

        // Find RECENT REQUESTS divider and rows
        var recentDividerIdx = Array.FindIndex(lines, l => l.Contains("──────── ─────────── ─────────────────"));
        Assert.True(recentDividerIdx >= 0);
        var recentHeader = lines[recentDividerIdx - 1];
        var recentDivider = lines[recentDividerIdx];
        Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(recentHeader));
        Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(recentDivider));
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(79, TerminalMonitorRenderer.GetDisplayWidth(lines[recentDividerIdx + i]));
        }
    }

    [Theory]
    [InlineData("http://localhost:11430/monitor")]
    [InlineData("http://192.168.1.100:11430/monitor")]
    [InlineData("http://very-long-domain-name-for-testing-purposes.local:11430/monitor")]
    public void Render_VariousStatesAndUrls_NeverExceeds79Columns(string monitorUrl)
    {
        var emptyState = CreateSampleState();
        var emptyRendered = TerminalMonitorRenderer.Render(emptyState, monitorUrl, enableAnsi: false);
        foreach (var line in emptyRendered.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (string.IsNullOrEmpty(line)) continue;
            Assert.True(TerminalMonitorRenderer.GetDisplayWidth(line) <= 79, $"Line exceeded 79 cols: '{line}'");
        }

        var fullState = CreateSampleState(
            cloudEnabled: true,
            cost: Cost(999.99, 123.45, ("Local", 876.54), ("Remote", 123.45)),
            todayLocal: new ActivityStatisticsTotals(100, 1000000, 500000),
            last7Local: new ActivityStatisticsTotals(1000, 10000000, 5000000));
        var fullRendered = TerminalMonitorRenderer.Render(fullState, monitorUrl, enableAnsi: true);
        foreach (var line in fullRendered.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (string.IsNullOrEmpty(line)) continue;
            Assert.True(TerminalMonitorRenderer.GetDisplayWidth(line) <= 79, $"Line exceeded 79 cols: '{line}'");
        }
    }
}
