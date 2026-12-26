using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Media;
using Avalonia.Styling;
using OllamaRouter.App.ViewModels;
using OllamaRouter.App.Views;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Agents &amp; Sessions view layout contract tests (task #129): pins the CLOUD VALUE rename
/// (no "EST. COST" header anywhere; exactly four "CLOUD VALUE" labels), the right-alignment of
/// every numeric column (header AND values, matched per <see cref="Grid.GetColumn"/>), the
/// byte-identical header/row <see cref="Grid.ColumnDefinitions"/>, and the scoped
/// <c>ListBox &gt; ListBoxItem</c> padding-zero style that neutralizes the Semi theme's 12px
/// ListBoxItem padding (the root cause of the header/value offset).
/// </summary>
/// <remarks>
/// [Collection("Avalonia")] (task #129): this class creates <see cref="AgentSessionsView"/>
/// control trees, so it must never run in parallel with the other Avalonia-control-creating test
/// classes (PreloadDialogLayoutTests, ProportionalPanelTests) — Avalonia 12 keeps process-wide
/// mutable state for that (the thread-unsafe AvaloniaPropertyDictionaryPool static stack and the
/// first-touch-owned Dispatcher.UIThread), which corrupts under concurrent control construction.
/// </remarks>
[Collection("Avalonia")]
public sealed class AgentSessionsViewLayoutTests
{
    private static readonly int[] MainNumericColumns = [1, 2, 3, 4, 5, 7, 8];
    private static readonly int[] MainTextColumns = [0, 6]; // AGENT / SESSION ID, LAST SEEN
    private static readonly int[] DetailNumericColumns = [0, 1, 2, 3, 4, 6, 7, 8];
    private static readonly int[] DetailTextColumns = [5]; // LAST SEEN
    private static readonly int[] TargetNumericColumns = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly int[] TargetTextColumns = [0]; // TARGET

    // Task #145: table-grid width budget at the 960px minimum window (A1):
    // 960 − 12 (TabControl Margin="6,4,6,6") − 24 (view StackPanel margin 12px each side)
    // − 28 (card Border padding 14px each side) = 896. Star columns contribute 0 fixed width.
    private const int MinWindowTableBudget = 896;

    private static readonly DateTimeOffset FixedLastSeenAt = new(2026, 11, 19, 20, 35, 7, TimeSpan.Zero);

    // ── AC1: EST. COST → CLOUD VALUE rename (data bindings untouched) ──

    [Fact]
    public void View_ContainsNoEstCostLabel()
    {
        var texts = AllControls(LoadView())
            .OfType<TextBlock>()
            .Select(tb => tb.Text)
            .Where(t => t is not null)
            .ToList();

        Assert.DoesNotContain(texts, t => t!.StartsWith("EST. COST", StringComparison.Ordinal));
    }

    [Fact]
    public void View_ContainsExactlyFourCloudValueLabels()
    {
        // Three table headers (main sessions, session detail, per-target) + one summary card label.
        var count = AllControls(LoadView())
            .OfType<TextBlock>()
            .Count(tb => tb.Text == "CLOUD VALUE");

        Assert.Equal(4, count);
    }

    [Fact]
    public void CloudValueCells_StillBindToFormattedCloudValue()
    {
        var tables = LoadTables();

        // Main sessions row, session detail, and per-target breakdown all keep the cloud-value
        // binding; only the header text changed.
        AssertTextBindingPath(tables.MainRow, 7, "FormattedCloudValue");
        AssertTextBindingPath(tables.DetailRow, 6, "SelectedRow.FormattedCloudValue");
        AssertTextBindingPath(tables.TargetRow, 6, "FormattedCloudValue");

        // Summary card still feeds the aggregate cloud value under the renamed label.
        var summaryValue = AllControls(tables.View).OfType<TextBlock>().SingleOrDefault(tb =>
            BindingPath(tb, TextBlock.TextProperty) == "Summary.FormattedTotalCloudValue");
        Assert.True(summaryValue is not null,
            "summary card value no longer binds to Summary.FormattedTotalCloudValue");
    }

    // ── AC2: numeric columns right-aligned (header and values); text columns stay left ──

    [Fact]
    public void AllTables_NumericColumns_AreRightAlignedInHeaderAndValues()
    {
        var tables = LoadTables();

        AssertColumnsAligned("main sessions table", tables.MainHeader, tables.MainRow,
            MainNumericColumns, MainTextColumns);
        AssertColumnsAligned("session detail table", tables.DetailHeader, tables.DetailRow,
            DetailNumericColumns, DetailTextColumns);
        AssertColumnsAligned("per-target breakdown table", tables.TargetHeader, tables.TargetRow,
            TargetNumericColumns, TargetTextColumns);
    }

    // ── AC3: header and row grids declare identical column widths ──

    [Fact]
    public void AllTables_HeaderAndRowGrids_DeclareIdenticalColumnWidths()
    {
        var tables = LoadTables();

        AssertSameColumnWidths("main sessions table", tables.MainHeader, tables.MainRow);
        AssertSameColumnWidths("session detail table", tables.DetailHeader, tables.DetailRow);
        AssertSameColumnWidths("per-target breakdown table", tables.TargetHeader, tables.TargetRow);
    }

    // ── AC: ColumnSpacing=8 on every table grid; header/row parity; net-neutral totals (task #132) ──

    [Fact]
    public void AllTables_CarryColumnSpacingOf8()
    {
        var tables = LoadTables();

        foreach (var grid in AllTableGrids(tables))
        {
            Assert.True(grid.ColumnSpacing == 8.0,
                $"grid [{string.Join(",", grid.ColumnDefinitions.Select(c => c.Width.ToString()))}] " +
                $"has ColumnSpacing {grid.ColumnSpacing}, expected 8");
        }
    }

    [Fact]
    public void AllTables_HeaderAndRowGrids_DeclareIdenticalColumnSpacing()
    {
        var tables = LoadTables();

        AssertSpacingParity("main sessions table", tables.MainHeader, tables.MainRow);
        AssertSpacingParity("session detail table", tables.DetailHeader, tables.DetailRow);
        AssertSpacingParity("per-target breakdown table", tables.TargetHeader, tables.TargetRow);
    }

    [Fact]
    public void AllTables_TotalRenderedWidths_FitTheMinWindowBudget()
    {
        var tables = LoadTables();

        // Task #145: the outer ScrollViewer's horizontal scrollbar is disabled, so every table
        // (and the summary stats grid) must render fully inside the 896px budget of the 960px
        // minimum window (Σ fixed pixel widths + (n−1)×spacing; star columns contribute 0).
        var summaryGrid = SummaryStatsGrid(tables.View);
        var tablesByGrid = new[]
        {
            ("main sessions table", tables.MainHeader),
            ("session detail table", tables.DetailHeader),
            ("per-target breakdown table", tables.TargetHeader),
            ("summary stats grid", summaryGrid),
        };
        foreach (var (name, grid) in tablesByGrid)
        {
            var total = TotalRenderedWidth(grid);
            Assert.True(total <= MinWindowTableBudget,
                $"{name} renders {total}px wide, but the min-window table budget is {MinWindowTableBudget}px");
        }
    }

    [Fact]
    public void SessionsTable_SessionIdColumn_IsStar()
    {
        var tables = LoadTables();

        // Task #145: AGENT / SESSION ID absorbs the remaining width (star) so session IDs render
        // in full at 960px (216px, up from the fixed 156).
        Assert.True(tables.MainHeader.ColumnDefinitions[0].Width.IsStar,
            $"AGENT / SESSION ID column is {tables.MainHeader.ColumnDefinitions[0].Width}, expected star");
    }

    [Fact]
    public void SummaryGrid_ColumnSpacingIs12()
    {
        var tables = LoadTables();

        // Task #145: the summary grid is NOT a table grid — its ColumnSpacing tightened from 16
        // to 12 so its declared bounds fit the 896px budget (total 890) with zero visible change.
        var summaryGrid = SummaryStatsGrid(tables.View);
        Assert.True(summaryGrid.ColumnSpacing == 12.0,
            $"summary stats grid has ColumnSpacing {summaryGrid.ColumnSpacing}, expected 12");
    }

    [Fact]
    public void LastSeenCells_FormatWithMMddHHmm()
    {
        var tables = LoadTables();

        // Task #145: LAST SEEN dropped the date+year and seconds — both the sessions table and
        // the Session Detail figures grid render "MM-dd HH:mm" (e.g. 11-19 20:35). The row grids
        // are built detached, so the DataContext is set on the LAST SEEN cell itself (the
        // main-table binding path is LastSeenAt; the detail binding path is SelectedRow.LastSeenAt,
        // so its DataContext must be an AgentSessionsViewModel).
        var row = new AgentSessionRow("agent-1", 1, 100, 10, 50, 0.0, FixedLastSeenAt, null, null, null, null, null, null);

        var expectedLocal = FixedLastSeenAt.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        var mainLastSeen = tables.MainRow.Children.OfType<TextBlock>()
            .Single(tb => Grid.GetColumn(tb) == 6);
        mainLastSeen.DataContext = row;
        Assert.Equal(expectedLocal, mainLastSeen.Text);

        var detailLastSeen = tables.DetailRow.Children.OfType<TextBlock>()
            .Single(tb => Grid.GetColumn(tb) == 5);
        var viewModel = new AgentSessionsViewModel(() => new FakeRouterApiClient());
        viewModel.SelectedRow = row;
        detailLastSeen.DataContext = viewModel;
        Assert.Equal(expectedLocal, detailLastSeen.Text);
    }

    [Fact]
    public void OuterScrollViewer_DisablesHorizontalScroll()
    {
        var view = LoadView();

        // Task #145: no page-level horizontal scroll — everything must fit the 960px minimum window.
        var scrollView = AllControls(view).OfType<ScrollViewer>().First();
        Assert.Equal(ScrollBarVisibility.Disabled, scrollView.HorizontalScrollBarVisibility);
    }

    // ── AC4: ListBoxItem padding offset neutralized, no compensating margins ──

    [Fact]
    public void SessionsListBox_ZeroesListBoxItemPaddingViaScopedStyle()
    {
        var view = LoadView();
        // Task #204: the wallet card adds a SECOND ListBox (WalletRows) — the sessions list
        // is the one bound to Sessions.
        var listBox = AllControls(view).OfType<ListBox>().Single(IsItemsBoundTo<ListBox>("Sessions"));

        var style = listBox.Styles.OfType<Style>().Single(s =>
            s.Selector?.ToString() == "ListBox > ListBoxItem");

        var setter = style.Setters.OfType<Setter>().Single();
        Assert.NotNull(setter.Property);
        Assert.Equal("Padding", setter.Property.Name);
        Assert.Equal(new Thickness(0), Assert.IsType<Thickness>(setter.Value));
    }

    [Fact]
    public void AllTables_HeaderAndRowGrids_HaveNoHorizontalMargin()
    {
        var tables = LoadTables();

        foreach (var grid in new[]
                 {
                     tables.MainHeader, tables.MainRow,
                     tables.DetailHeader, tables.DetailRow,
                     tables.TargetHeader, tables.TargetRow,
                 })
        {
            Assert.True(grid.Margin.Left == 0 && grid.Margin.Right == 0,
                $"grid with ColumnDefinitions [{string.Join(",", grid.ColumnDefinitions.Select(c => c.Width.ToString()))}] " +
                $"has a horizontal margin ({grid.Margin.Left}, {grid.Margin.Right}) shifting it away from the other grid");
        }
    }

    // ── AC5: regression guards for the untouched parts of the view ──

    [Fact]
    public void EmptyStateHint_IsStillPresent()
    {
        var hint = AllControls(LoadView())
            .OfType<TextBlock>()
            .FirstOrDefault(tb => (tb.Text ?? string.Empty).StartsWith("No agent sessions recorded yet", StringComparison.Ordinal));

        Assert.True(hint is not null, "empty-state hint TextBlock is missing from the view");
    }

    [Fact]
    public void AgentIdCell_StillTrimsWithEllipsisAndTooltip()
    {
        var tables = LoadTables();
        var agentCell = tables.MainRow.Children
            .OfType<TextBlock>()
            .Single(tb => Grid.GetColumn(tb) == 0);

        Assert.Equal(TextTrimming.CharacterEllipsis, agentCell.TextTrimming);
        Assert.True(BindingOperations.GetBindingExpressionBase(agentCell, ToolTip.TipProperty) is not null,
            "agent ID cell lost its ToolTip.Tip binding");
    }

    // ── Shared helpers ──

    /// <summary>
    /// The summary stats grid (locatable via its "ACTUAL COST" label, which sits inside one of
    /// the grid's direct-child StackPanels — not a direct grid child, and not reachable from an
    /// ancestor grid's direct children).
    /// </summary>
    private static Grid SummaryStatsGrid(Control view) =>
        AllControls(view).OfType<Grid>().Single(g =>
            g.Children.OfType<StackPanel>().Any(sp =>
                AllControls(sp).OfType<TextBlock>().Any(tb => tb.Text == "ACTUAL COST")));

    private static void AssertColumnsAligned(string tableName, Grid header, Grid row, int[] numericColumns, int[] textColumns)
    {
        Assert.Equal(header.ColumnDefinitions.Count, row.ColumnDefinitions.Count);

        for (var col = 0; col < header.ColumnDefinitions.Count; col++)
        {
            var headerBlock = header.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == col);

            if (numericColumns.Contains(col))
            {
                var valueBlock = row.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == col);
                Assert.True(headerBlock.TextAlignment == TextAlignment.Right,
                    $"{tableName}: column {col} header is {headerBlock.TextAlignment}, expected Right");
                Assert.True(valueBlock.TextAlignment == TextAlignment.Right,
                    $"{tableName}: column {col} value is {valueBlock.TextAlignment}, expected Right");
            }
            else if (textColumns.Contains(col))
            {
                Assert.True(headerBlock.TextAlignment == TextAlignment.Start,
                    $"{tableName}: text column {col} header is {headerBlock.TextAlignment}, expected Start (left)");
                var valueBlock = row.Children.OfType<TextBlock>().FirstOrDefault(tb => Grid.GetColumn(tb) == col);
                if (valueBlock is not null) // per-target col 0 is a StackPanel, not a TextBlock
                    Assert.True(valueBlock.TextAlignment == TextAlignment.Start,
                        $"{tableName}: text column {col} value is {valueBlock.TextAlignment}, expected Start (left)");
            }
        }
    }

    private static void AssertSpacingParity(string tableName, Grid header, Grid row)
    {
        Assert.True(header.ColumnSpacing == row.ColumnSpacing,
            $"{tableName}: header grid declares ColumnSpacing {header.ColumnSpacing} " +
            $"but the row grid declares {row.ColumnSpacing}");
    }

    private static IEnumerable<Grid> AllTableGrids(
        (AgentSessionsView View, Grid MainHeader, Grid MainRow,
         Grid DetailHeader, Grid DetailRow, Grid TargetHeader, Grid TargetRow) tables)
    {
        yield return tables.MainHeader;
        yield return tables.MainRow;
        yield return tables.DetailHeader;
        yield return tables.DetailRow;
        yield return tables.TargetHeader;
        yield return tables.TargetRow;
    }

    /// <summary>
    /// Total rendered width of a table grid: Σ fixed pixel column widths + (n-1)×ColumnSpacing
    /// (star columns contribute no fixed width).
    /// </summary>
    private static int TotalRenderedWidth(Grid grid)
    {
        var fixedSum = grid.ColumnDefinitions
            .Where(c => c.Width.IsAbsolute)
            .Sum(c => (int)c.Width.Value);
        return fixedSum + (grid.ColumnDefinitions.Count - 1) * (int)grid.ColumnSpacing;
    }

    private static void AssertSameColumnWidths(string tableName, Grid header, Grid row)
    {
        Assert.Equal(header.ColumnDefinitions.Count, row.ColumnDefinitions.Count);
        for (var i = 0; i < header.ColumnDefinitions.Count; i++)
        {
            Assert.True(header.ColumnDefinitions[i].Width.Equals(row.ColumnDefinitions[i].Width),
                $"{tableName}: column {i} width is {header.ColumnDefinitions[i].Width} in the header grid " +
                $"but {row.ColumnDefinitions[i].Width} in the row grid");
        }
    }

    private static void AssertTextBindingPath(Grid row, int column, string expectedPath)
    {
        var block = row.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == column);
        var actual = BindingPath(block, TextBlock.TextProperty);
        Assert.True(actual == expectedPath,
            $"cell in {cellDescription(row)} col {column} binds to [{actual}], expected [{expectedPath}]");
    }

    private static string cellDescription(Grid row) =>
        $"grid [{string.Join(",", row.ColumnDefinitions.Select(c => c.Width.ToString()))}]";

    /// <summary>
    /// Returns the XAML path of the binding on <paramref name="property"/> (e.g.
    /// <c>FormattedCloudValue</c>), or null when the property carries no binding.
    /// Avalonia 12's concrete <c>BindingExpression</c> type is internal, so the
    /// human-readable <c>Description</c> is read reflectively.
    /// </summary>
    private static string? BindingPath(Control element, AvaloniaProperty property)
    {
        var expression = BindingOperations.GetBindingExpressionBase(element, property);
        return expression?.GetType().GetProperty("Description")?.GetValue(expression) as string;
    }

    private static AgentSessionsView LoadView()
    {
        // Avalonia 12 source-generates the XAML: the full content tree is built in the
        // constructor — no Application / headless platform needed (and HeadlessUnitTestSession
        // is deliberately avoided: it deadlocks in this environment).
        var view = new AgentSessionsView();
        HeadlessThemeHelper.Apply(view);
        view.ApplyTemplate();
        return view;
    }

    private static (AgentSessionsView View, Grid MainHeader, Grid MainRow,
                    Grid DetailHeader, Grid DetailRow, Grid TargetHeader, Grid TargetRow) LoadTables()
    {
        var view = LoadView();
        var all = AllControls(view).ToList();

        var mainHeader = HeaderGrid(all, "AGENT / SESSION ID");
        var detailHeader = all.OfType<Grid>().Single(g =>
            g.Children.OfType<TextBlock>().Any(tb => tb.Text == "REQUESTS") &&
            g.Children.OfType<TextBlock>().Any(tb => tb.Text == "SAVINGS"));
        var targetHeader = all.OfType<Grid>().Single(g =>
            g.Children.OfType<TextBlock>().Any(tb => tb.Text == "TARGET") &&
            g.Children.OfType<TextBlock>().Any(tb => tb.Text == "ELECTRICITY"));

        var listBox = all.OfType<ListBox>().Single(IsItemsBoundTo<ListBox>("Sessions"));
        var targetItemsControl = all.OfType<ItemsControl>().Single(ic => ItemsBindingPath(ic) == "SelectedTargetRows");

        var mainRow = BuildItemGrid(listBox);
        var targetRow = BuildItemGrid(targetItemsControl);

        // The session-detail value grid is the second grid sharing the detail header's exact
        // ColumnDefinitions (its TextBlocks are all binding-driven, so Text is null pre-databinding).
        var detailRow = all.OfType<Grid>().Single(g =>
            !ReferenceEquals(g, detailHeader) &&
            HasSameColumnWidths(g, detailHeader) &&
            g.Children.OfType<TextBlock>().All(tb => string.IsNullOrEmpty(tb.Text)));

        return (view, mainHeader, mainRow, detailHeader, detailRow, targetHeader, targetRow);
    }

    // ── Task #204: the "Agent Wallets & Spending" card ──

    [Fact]
    public void WalletCard_Exists_WithPeriodSelector_WalletTableAndDrillDown()
    {
        var all = AllControls(LoadView()).ToList();

        // The period selector (Today / 7d / 30d / All) drives the spend window.
        var periodCombo = all.OfType<ComboBox>().Single(c =>
            BindingPath(c, ItemsControl.ItemsSourceProperty) == "WalletPeriodOptions");
        Assert.Equal("SelectedWalletPeriod", BindingPath(periodCombo, ComboBox.SelectedItemProperty));

        // The wallet list (ALL wallet rows incl. Unlimited — decision D4) + its drill-down.
        Assert.NotNull(all.OfType<ListBox>().SingleOrDefault(IsItemsBoundTo<ListBox>("WalletRows")));
        Assert.NotNull(all.OfType<ItemsControl>().SingleOrDefault(ic => ItemsBindingPath(ic) == "SelectedWalletModelRows"));

        // The card title.
        Assert.Contains(all.OfType<TextBlock>(), tb => tb.Text == "Agent Wallets & Spending");
    }

    [Fact]
    public void WalletPeriodComboBox_RendersLabelViaItemTemplate_NotRecordToString()
    {
        var all = AllControls(LoadView()).ToList();

        // Locate the PERIOD ComboBox exactly as the existing wallet-card test does.
        var periodCombo = all.OfType<ComboBox>().Single(c =>
            BindingPath(c, ItemsControl.ItemsSourceProperty) == "WalletPeriodOptions");

        // AC3 guard: the selection bindings that drive the period query are untouched.
        Assert.Equal("SelectedWalletPeriod", BindingPath(periodCombo, ComboBox.SelectedItemProperty));

        // Task #267: the display path is Label via ItemTemplate — this is the red/green pin
        // (ItemTemplate is null pre-fix, so IsType fails without the XAML change).
        var template = Assert.IsType<DataTemplate>(periodCombo.ItemTemplate);
        var built = template.Build(null);
        var labelCell = AllControls(built!).OfType<TextBlock>().Single();
        Assert.Equal("Label", BindingPath(labelCell, TextBlock.TextProperty));

        // AC2 (selection box): Avalonia coerces SelectionBoxItemTemplate to the effective
        // ItemTemplate (ComboBox.cs 12.1.6: CoerceSelectionBoxItemTemplate + the
        // ItemTemplateProperty → CoerceValue handler) and Semi.Avalonia 12.1.0.1 binds the
        // selection-box ContentPresenter.ContentTemplate to it — so the same template also
        // renders the closed box. Pin the coercion result structurally.
        Assert.Same(periodCombo.ItemTemplate, periodCombo.SelectionBoxItemTemplate);

        // AC1 (data level): the four labels rendered by the dropdown, exactly.
        var viewModel = new AgentSessionsViewModel(() => new FakeRouterApiClient());
        Assert.Equal(["Today", "Last 7 days", "Last 30 days", "All"],
            viewModel.WalletPeriodOptions.Select(o => o.Label));
    }

    [Fact]
    public void WalletCard_PrecedesSessionsTableCard()
    {
        var view = LoadView();
        var outerPanel = AllControls(view).OfType<ScrollViewer>().First().Content as StackPanel;
        Assert.NotNull(outerPanel);

        var cards = outerPanel!.Children.OfType<Border>().ToList();
        var walletIndex = cards.FindIndex(card =>
            AllControls(card).OfType<TextBlock>().Any(tb => tb.Text == "Agent Wallets & Spending"));
        var sessionsIndex = cards.FindIndex(card =>
            AllControls(card).OfType<TextBlock>().Any(tb => tb.Text == "AGENT / SESSION ID"));

        Assert.True(walletIndex >= 0, "wallet card not found");
        Assert.True(sessionsIndex >= 0, "sessions card not found");
        Assert.True(walletIndex < sessionsIndex,
            $"expected Agent Wallets & Spending card ({walletIndex}) before Sessions table card ({sessionsIndex})");
        Assert.Contains(AllControls(cards[sessionsIndex]).OfType<TextBlock>(), tb => tb.Text == "Agent Sessions");
    }

    [Fact]
    public void WalletTable_HeaderAndRowGrids_HaveIdenticalWidths_AndFitTheMinWindowBudget()
    {
        var all = AllControls(LoadView()).ToList();

        var header = HeaderGrid(all, "WALLET LIMIT");
        var walletListBox = all.OfType<ListBox>().Single(IsItemsBoundTo<ListBox>("WalletRows"));
        var row = BuildItemGrid(walletListBox);

        // Wallet ListBox zeroes Semi theme padding so headers and rows align.
        var style = walletListBox.Styles.OfType<Style>().Single(s =>
            s.Selector?.ToString() == "ListBox > ListBoxItem");
        var setter = style.Setters.OfType<Setter>().Single();
        Assert.Equal("Padding", setter.Property?.Name);
        Assert.Equal(new Thickness(0), (Thickness)setter.Value!);

        AssertSameColumnWidths("wallet table", header, row);
        Assert.True(header.ColumnSpacing == 6.0, $"wallet table header ColumnSpacing is {header.ColumnSpacing}, expected 6");
        AssertSpacingParity("wallet table", header, row);
        Assert.True(header.Margin.Left == 0 && header.Margin.Right == 0, "wallet header has horizontal margin");
        Assert.True(row.Margin.Left == 0 && row.Margin.Right == 0, "wallet row has horizontal margin");
        var remainingStarWidth = MinWindowTableBudget - TotalRenderedWidth(header);
        Assert.True(remainingStarWidth >= 200,
            $"the wallet table leaves only {remainingStarWidth}px for star columns at {MinWindowTableBudget}px budget");

        // All 10 labelled headers in exact order.
        var headers = header.Children.OfType<TextBlock>()
            .OrderBy(Grid.GetColumn)
            .Take(10)
            .Select(tb => tb.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(
            ["AGENT", "STATUS", "WALLET LIMIT", "REMAINING", "IN", "CACHED", "OUT", "SPEND", "ELECT COST", "SAVINGS"],
            headers);

        // Text columns [0, 1, 2] left-aligned; numeric columns [3..9] right-aligned.
        AssertColumnsAligned("wallet table", header, row, [3, 4, 5, 6, 7, 8, 9], [0, 1, 2]);

        // Metric row cell bindings.
        AssertTextBindingPath(row, 4, "InputTokens");
        AssertTextBindingPath(row, 5, "CachedInputTokens");
        AssertTextBindingPath(row, 6, "OutputTokens");
        AssertTextBindingPath(row, 7, "FormattedSpend");
        AssertTextBindingPath(row, 8, "FormattedElectricity");
        AssertTextBindingPath(row, 9, "FormattedSavings");

        // Verify TokenCountConverter formatting on IN / CACHED / OUT (populated & null).
        var totals = new OllamaRouter.Endpoints.RouterApi.Agents.RouterAgentUsageTotals(1, 1500, 200, 300, 50.0);
        var populated = new AgentWalletRow(
            "agent-1",
            new OllamaRouter.Endpoints.RouterApi.Wallets.RouterWalletItem { AgentId = "agent-1", Status = "ok" },
            new OllamaRouter.Endpoints.RouterApi.Agents.RouterAgentUsageItem("agent-1", FixedLastSeenAt, totals, totals, totals, 1.0, 0.1, 0.9, 0.2, 0.3, totals),
            "$",
            AgentWalletPeriod.Last7Days);
        var missingUsage = new AgentWalletRow(
            "agent-2",
            new OllamaRouter.Endpoints.RouterApi.Wallets.RouterWalletItem { AgentId = "agent-2", Status = "unlimited" },
            null,
            "$",
            AgentWalletPeriod.Last7Days);

        var inCell = row.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == 4);
        var cachedCell = row.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == 5);
        var outCell = row.Children.OfType<TextBlock>().Single(tb => Grid.GetColumn(tb) == 6);

        row.DataContext = populated;
        Assert.Equal("1.5k", inCell.Text);
        Assert.Equal("200", cachedCell.Text);
        Assert.Equal("300", outCell.Text);

        row.DataContext = missingUsage;
        Assert.Equal("-", inCell.Text);
        Assert.Equal("-", cachedCell.Text);
        Assert.Equal("-", outCell.Text);
    }

    private static Grid HeaderGrid(IReadOnlyList<Control> all, string marker) =>
        all.OfType<Grid>().Single(g => g.Children.OfType<TextBlock>().Any(tb => tb.Text == marker));

    // Task #204: the ItemsSource binding path of an ItemsControl ("Sessions" / "WalletRows" /
    // "SelectedTargetRows" / "SelectedWalletModelRows") — the disambiguator now that the tab
    // carries the wallet card's extra lists.
    private static string? ItemsBindingPath(ItemsControl itemsControl) =>
        BindingPath(itemsControl, ItemsControl.ItemsSourceProperty);

    private static Func<T, bool> IsItemsBoundTo<T>(string path) where T : ItemsControl =>
        itemsControl => ItemsBindingPath(itemsControl) == path;

    private static Grid BuildItemGrid(ItemsControl itemsControl)
    {
        var template = Assert.IsType<DataTemplate>(itemsControl.ItemTemplate);
        var built = template.Build(null);
        Assert.NotNull(built);
        return AllControls(built).OfType<Grid>().First();
    }

    private static bool HasSameColumnWidths(Grid grid, Grid other) =>
        grid.ColumnDefinitions.Count == other.ColumnDefinitions.Count &&
        Enumerable.Range(0, grid.ColumnDefinitions.Count)
            .All(i => grid.ColumnDefinitions[i].Width.Equals(other.ColumnDefinitions[i].Width));

    /// <summary>
    /// Walks the <em>content</em> tree (Panel children, Decorator child, ContentControl content),
    /// not the visual tree — visual children only materialize under a themed TopLevel.
    /// </summary>
    private static IEnumerable<Control> AllControls(Control root)
    {
        yield return root;

        var children = new List<Control>();
        if (root is Panel panel)
            children.AddRange(panel.Children);
        if (root is Decorator { Child: not null } decorator)
            children.Add(decorator.Child);
        if (root is ContentControl { Content: Control content })
            children.Add(content);

        foreach (var child in children.Distinct())
        {
            foreach (var descendant in AllControls(child))
                yield return descendant;
        }
    }
}
