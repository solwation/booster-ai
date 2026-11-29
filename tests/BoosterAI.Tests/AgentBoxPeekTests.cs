using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#221: hovering anywhere over a row's closed agent box previews the same status popup as the status column.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AgentBoxPeekTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-agentpeek-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public AgentBoxPeekTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Whether a pointer can reach <paramref name="visual"/> through every ancestor up to <paramref name="top"/>.</summary>
    private static bool Reachable(Visual visual, Visual top)
    {
        for (var v = visual; v is not null && v != top; v = v.GetVisualParent())
            if (v is InputElement { IsHitTestVisible: false } || !v.IsVisible) return false;
        return true;
    }

    [Fact]
    public void HoverOverTheClosedAgentBoxShowsTheStatusPopup()
    {
        var results = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { Tabs = [
                new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true },
                new TabConfig { Name = "Boreal", Directory = "/srv/boreal", Enabled = true, Llm = "codex" }] });
            var window = new MainWindow(vm) { Width = 1400, Height = 700 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                return window.GetVisualDescendants().OfType<ComboBox>().Where(b => b.Classes.Contains("agent-choice") && b.IsEffectivelyVisible)
                    .Select(box =>
                    {
                        var host = (Panel)box.GetVisualParent()!;
                        // Any reachable control inside the box or its meters with a tip of its own would win over the host's popup.
                        var competing = host.GetVisualDescendants().OfType<Control>()
                            .Where(c => ToolTip.GetTip(c) is not null && Reachable(c, host)).Select(c => c.GetType().Name).ToList();
                        var presenter = box.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "ContentPresenter");
                        return (Tip: ToolTip.GetTip(host), Competing: competing, ContentHittable: presenter.IsHitTestVisible,
                            Context: host.DataContext == box.DataContext && host.DataContext is TabViewModel);
                    }).ToList();
            }
            finally { window.Close(); }
        });
        Assert.Equal(2, results.Count);
        Assert.All(results, r =>
        {
            Assert.IsType<StatusPeekView>(Assert.IsType<ToolTip>(r.Tip).Content);
            Assert.Empty(r.Competing);
            Assert.False(r.ContentHittable);
            Assert.True(r.Context);
        });
    }

    /// <summary>
    /// #309, #330: the closed Agent box holds no meters and its content is centred; the tab's meters are in the usage column, beside
    /// the status column with the dot and ↻ / Start, with clear room to the row's edges, in the wide and compact columns and at zoom
    /// 50–200 %. The meters have the same width, and show their percentages, on every row, with or without ↻ / Continue.
    /// </summary>
    [Theory]
    [InlineData(100, 1100)]
    [InlineData(100, 900)]
    [InlineData(50, 1100)]
    [InlineData(67, 1100)]
    [InlineData(150, 1650)]
    [InlineData(200, 1800)]
    public void TheMetersSitInTheUsageColumnWithRoomAndTheClosedBoxIsCentred(int zoom, int width)
    {
        const double room = 8; // the least space between a meter or the share's text and the row's top or bottom edge
        var rows = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                MainZoomPercent = zoom,
                DefaultAccountNames = new() { ["claude"] = "Privat" },
                Accounts = [new AgentAccount { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
                Tabs = [
                    new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" },
                    new TabConfig { Name = "Boreal", Directory = "/srv/boreal", Enabled = true, Llm = "codex" },
                    new TabConfig { Name = "Cirrus", Directory = "/srv/cirrus", Enabled = true, Llm = "claude", Account = "claude-work" },
                    new TabConfig { Name = "Delta", Directory = "/srv/delta", Enabled = true, Llm = "claude" },
                    new TabConfig { Name = "Eko", Directory = "/srv/eko", Enabled = true, Llm = "agy" },
                    new TabConfig { Name = "Fjord", Directory = "/srv/fjord", Enabled = true, Llm = "claude" },
                    new TabConfig { Name = "Granit", Directory = "/srv/granit", Enabled = true, Llm = "codex" }],
            });
            vm.ShowSampleStatus(); // running, watching, exited, closed (↻ and Continue), failed, starting; Granit never started
            vm.ShowSampleLimitsForAll();
            var window = new MainWindow(vm) { Width = width, Height = 900 };
            window.Show();
            for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            try
            {
                return window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row") && b.IsEffectivelyVisible).Select(row =>
                {
                    var tab = (TabViewModel)row.DataContext!;
                    var box = row.GetVisualDescendants().OfType<ComboBox>().Single(b => b.Classes.Contains("agent-choice"));
                    var host = (Panel)box.GetVisualParent()!;
                    var boxBars = host.GetVisualDescendants().OfType<ProgressBar>().Count(p => p.IsEffectivelyVisible);
                    // The closed box's content: its item's grid, measured against the box's own outline.
                    var content = box.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "ContentPresenter")
                        .GetVisualDescendants().OfType<Grid>().First();
                    var contentTop = content.TranslatePoint(new Point(0, 0), box)!.Value.Y;
                    var gapAbove = contentTop;
                    var gapBelow = box.Bounds.Height - contentTop - content.Bounds.Height;

                    Rect? Of(Visual? v) => v is null ? null : new Rect(v.TranslatePoint(new Point(0, 0), row)!.Value, v.Bounds.Size);
                    var meters = row.GetVisualDescendants().OfType<QuotaMetersView>().Single(m => m.IsEffectivelyVisible);
                    var metersBox = Of(meters)!.Value;
                    var usage = row.GetVisualDescendants().OfType<StatusPeekButton>().Single(b => b.Classes.Contains("usage-cell"));
                    var usageBox = Of(usage)!.Value;
                    var cell = row.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("status-cell"));
                    var cellBox = Of(cell)!.Value;
                    var dot = Of(row.GetVisualDescendants().OfType<StatusDotView>().SingleOrDefault(d => d.IsEffectivelyVisible));
                    var text = Of(row.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.Classes.Contains("status-indicator") && t.IsEffectivelyVisible));
                    // The row actions in the status column: ↻ / Continue (#319) or Start (#198).
                    var actions = row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.GetVisualAncestors().Contains(cell) && b is not StatusPeekButton)
                        .Select(b => Of(b)!.Value).ToList();
                    var bars = meters.GetVisualDescendants().OfType<ProgressBar>().Where(p => p.IsEffectivelyVisible).Select(p => Of(p)!.Value).ToList();
                    var pcts = meters.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("meter-pct") && t.IsEffectivelyVisible)
                        .Select(t => (Box: Of(t)!.Value, t.Text, t.Opacity)).ToList();
                    return (tab.Name, BoxBars: boxBars, GapAbove: gapAbove, GapBelow: gapBelow, BoxHeight: box.Bounds.Height, RowHeight: row.Bounds.Height,
                        Meters: metersBox, Usage: usageBox, Cell: cellBox, Dot: dot, Text: text, Actions: actions, Reload: tab.ShowReload, Bars: bars, Pcts: pcts,
                        UsageTabStop: usage.IsTabStop, HasStatus: tab.HasStatus, UsageName: AutomationProperties.GetName(usage));
                }).ToList();
            }
            finally { window.Close(); }
        });
        Assert.Equal(7, rows.Count);
        Assert.All(rows, r =>
        {
            var at = $"{r.Name} at {zoom} %, {width} px";
            Assert.True(r.BoxBars == 0, $"{at}: {r.BoxBars} meters in the closed Agent box");
            Assert.True(Math.Abs(r.GapAbove - r.GapBelow) <= 1, $"{at}: Agent box content {r.GapAbove:0.#} px from the top, {r.GapBelow:0.#} px from the bottom");
            Assert.Equal(34, r.BoxHeight);
            Assert.True(r.RowHeight <= 56, $"{at}: the row grew to {r.RowHeight} px"); // 34 px fields, 10 px padding, an outline on a card
            Assert.True(r.Meters.Width >= QuotaMetersView.MeterWidth - 0.5, $"{at}: meters squeezed to {r.Meters.Width} px");
            Assert.All(r.Bars, b => Assert.True(b.Width >= QuotaMetersView.MeterWidth - 0.5, $"{at}: a bar squeezed to {b.Width} px"));
            Assert.True(r.Meters.Top >= room && r.RowHeight - r.Meters.Bottom >= room, $"{at}: meters {r.Meters} in a {r.RowHeight} px row");
            Assert.True(r.Meters.Left >= r.Usage.Left - 0.5 && r.Meters.Right <= r.Usage.Right + 0.5, $"{at}: meters {r.Meters} outside the usage column {r.Usage}");
            Assert.True(r.Usage.Left >= r.Cell.Right - 0.5, $"{at}: the usage column {r.Usage} overlaps the status column {r.Cell}");
            // #330: the status column's dot, indicator and ↻ / Start stay inside it, left of the meters.
            if (r.Dot is { } dot) Assert.True(dot.Left >= r.Cell.Left && dot.Right <= r.Cell.Right, $"{at}: dot {dot} outside the status column {r.Cell}");
            if (r.Text is { } text) Assert.True(text.Right <= r.Cell.Right + 0.5, $"{at}: indicator {text} outside the status column {r.Cell}");
            Assert.All(r.Actions, a => Assert.True(a.Left >= r.Cell.Left - 0.5 && a.Right <= r.Cell.Right + 0.5 && a.Right <= r.Meters.Left, $"{at}: row action {a} outside the status column {r.Cell}"));
            if (r.Text is { } t2 && r.Actions.Count > 0) Assert.True(t2.Right <= r.Actions.Min(a => a.Left) + 0.5, $"{at}: indicator {t2} under the row action");
            // Every row shows its percentages, also with ↻ / Continue (#330); an unknown window its muted dash, never a guessed 0 %.
            Assert.All(r.Pcts, p => Assert.True(p.Opacity >= 0.45 && !string.IsNullOrEmpty(p.Text), $"{at}: percentage hidden ({p.Text}, {p.Opacity})")); // muted 0.45 while unknown (#219)
            Assert.NotEmpty(r.UsageName ?? "");
            // The usage column is a tab stop only where no status button gives the keyboard the popup.
            Assert.Equal(!r.HasStatus, r.UsageTabStop);
        });
        Assert.Contains(rows, r => r.Reload);
        Assert.Contains(rows, r => !r.Reload);
        // The bars and percentages are in the same columns on every row, with or without ↻ / Continue (#330).
        var bar = rows.SelectMany(r => r.Bars).ToList();
        Assert.True(bar.Select(b => Math.Round(b.Left, 1)).Distinct().Count() == 1 && bar.Select(b => Math.Round(b.Width, 1)).Distinct().Count() == 1,
            "the bars differ between rows: " + string.Join(", ", bar));
        var pctEnds = rows.SelectMany(r => r.Pcts).Select(p => Math.Round(p.Box.Right, 1)).Distinct().ToList();
        Assert.True(pctEnds.Count == 1, "the percentages end at different x: " + string.Join(", ", pctEnds));
        // Granit never started: no dot, but its agent's meters at the same place as the others'.
        var granit = Assert.Single(rows, r => r.Name == "Granit");
        Assert.Null(granit.Dot);
        Assert.Equal(rows[0].Meters.Left, granit.Meters.Left, 0.5);
    }

    /// <summary>
    /// #316: no tooltip of its own inside the meters (hovering shows the status popup), a window the agent lacks collapses so the single
    /// bar is centred, and the icon, bar and percentage columns are the same on every row.
    /// </summary>
    [Fact]
    public void TheMetersHaveNoTooltipsCollapseAnAbsentWindowAndShareColumns()
    {
        var rows = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                Accounts = [new AgentAccount { Id = "codex-b", Agent = "codex", Name = "Extra", Directory = "~/.codex-b" }, new AgentAccount { Id = "codex-c", Agent = "codex", Name = "Lite", Directory = "~/.codex-c" }],
                Tabs = [
                    new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" },
                    new TabConfig { Name = "Boreal", Directory = "/srv/boreal", Enabled = true, Llm = "codex" },
                    new TabConfig { Name = "Cirrus", Directory = "/srv/cirrus", Enabled = true, Llm = "codex", Account = "codex-c" }],
            });
            vm.ShowSampleStatus();
            vm.ShowSampleLimitsForAll();
            var window = new MainWindow(vm) { Width = 1100, Height = 700 };
            window.Show();
            for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            try
            {
                return window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row") && b.IsEffectivelyVisible).Select(row =>
                {
                    var view = row.GetVisualDescendants().OfType<QuotaMetersView>().Single(m => m.IsEffectivelyVisible);
                    var tips = view.GetVisualDescendants().OfType<Control>().Count(c => ToolTip.GetTip(c) is not null);
                    var lines = view.GetVisualDescendants().OfType<Grid>().Where(g => g.Classes.Contains("meter-line") && g.IsVisible).ToList();
                    double X(Visual v) => v.TranslatePoint(new Point(0, 0), row)!.Value.X;
                    var line = lines[0];
                    var icon = line.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First();
                    var bar = line.GetVisualDescendants().OfType<ProgressBar>().First();
                    var pct = line.GetVisualDescendants().OfType<TextBlock>().First();
                    return (((TabViewModel)row.DataContext!).Name, Tips: tips, Lines: lines.Count, Icon: X(icon), Bar: X(bar), BarEnd: X(bar) + bar.Bounds.Width,
                        PctEnd: X(pct) + pct.Bounds.Width, Above: lines[0].TranslatePoint(new Point(0, 0), view)!.Value.Y,
                        Below: view.Bounds.Height - lines[^1].TranslatePoint(new Point(0, 0), view)!.Value.Y - lines[^1].Bounds.Height);
                }).ToList();
            }
            finally { window.Close(); }
        });
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(0, r.Tips));
        var lite = Assert.Single(rows, r => r.Name == "Cirrus");
        Assert.Equal(1, lite.Lines); // the week only: the absent 5 h line is gone, not hidden in place
        Assert.True(Math.Abs(lite.Above - lite.Below) <= 1, $"single meter not centred: {lite.Above} above, {lite.Below} below");
        var two = rows.Where(r => r.Lines == 2).ToList();
        Assert.True(two.Count >= 2);
        Assert.All(two, r =>
        {
            Assert.Equal(two[0].Icon, r.Icon, 0.5);
            Assert.Equal(two[0].Bar, r.Bar, 0.5);
            Assert.Equal(two[0].BarEnd, r.BarEnd, 0.5);
            Assert.Equal(two[0].PctEnd, r.PctEnd, 0.5);
        });
        Assert.Equal(two[0].Icon, lite.Icon, 0.5);
    }
}
