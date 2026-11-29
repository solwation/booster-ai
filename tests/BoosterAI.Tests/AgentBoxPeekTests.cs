using Avalonia;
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
    /// #309: the closed Agent box holds no meters and its content is centred; the tab's meters are in the status column, under the
    /// remaining share and past the dot, with clear room to the row's edges, in the wide and compact columns and at zoom 50–200 %.
    /// </summary>
    [Theory]
    [InlineData(100, 1100)]
    [InlineData(100, 900)]
    [InlineData(50, 1100)]
    [InlineData(67, 1100)]
    [InlineData(150, 1650)]
    [InlineData(200, 1800)]
    public void TheMetersSitInTheStatusColumnWithRoomAndTheClosedBoxIsCentred(int zoom, int width)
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
                    var metersBox = Of(row.GetVisualDescendants().OfType<QuotaMetersView>().Single(m => m.IsEffectivelyVisible))!.Value;
                    var cell = row.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("status-cell"));
                    var cellLeft = cell.TranslatePoint(new Point(0, 0), row)!.Value.X;
                    var dot = Of(row.GetVisualDescendants().OfType<StatusDotView>().SingleOrDefault(d => d.IsEffectivelyVisible));
                    var text = Of(row.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.Classes.Contains("status-indicator") && t.IsEffectivelyVisible));
                    // The row actions (Start) to the right of the meters; ↻ (#319) stands over their percentage column instead.
                    var actions = row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.GetVisualAncestors().Contains(cell)
                        && b is not StatusPeekButton && !b.Classes.Contains("reload-overlay")).Select(b => Of(b)!.Value.X).DefaultIfEmpty(double.MaxValue).Min();
                    var reload = Of(row.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && b.Classes.Contains("reload-overlay")));
                    return (tab.Name, BoxBars: boxBars, GapAbove: gapAbove, GapBelow: gapBelow, BoxHeight: box.Bounds.Height, RowHeight: row.Bounds.Height,
                        Meters: metersBox, CellLeft: cellLeft, CellRight: cellLeft + cell.Bounds.Width, Dot: dot, Text: text, Actions: actions, Reload: reload);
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
            Assert.True(r.Meters.Top >= room && r.RowHeight - r.Meters.Bottom >= room, $"{at}: meters {r.Meters} in a {r.RowHeight} px row");
            Assert.True(r.Meters.Left >= r.CellLeft && r.Meters.Right <= r.CellRight, $"{at}: meters {r.Meters} outside the status column");
            Assert.True(r.Meters.Right + 4 <= r.Actions, $"{at}: meters {r.Meters} run into the row actions at {r.Actions}");
            if (r.Dot is { } dot) Assert.True(r.Meters.Left >= dot.Right, $"{at}: meters {r.Meters} meet the dot {dot}");
            // #313: the meters sit beside the dot and its "!" or "…", filling the cell's free width.
            if (r.Text is { } text) Assert.True(r.Meters.Left >= text.Right, $"{at}: meters {r.Meters} meet the indicator {text}");
        });
        // #319: ↻ stands in the percentage column and the bars are as long on its rows as on the others.
        var withReload = rows.Where(r => r.Reload is not null).ToList();
        Assert.NotEmpty(withReload);
        Assert.All(withReload, r => Assert.True(r.Reload!.Value.Right <= r.CellRight + 0.5 && r.Reload.Value.Left >= r.Meters.Right - 40 && r.Reload.Value.Left < r.Meters.Right,
            $"{r.Name}: ↻ {r.Reload} not over the percentage column of the meters {r.Meters}"));
        var statusRows = rows.Where(r => r.Dot is not null).Select(r => r.Meters.Width).Distinct().ToList();
        Assert.True(statusRows.Count == 1, "the meters are as wide on rows with and without ↻: " + string.Join(", ", statusRows));
        // Granit never started: no dot, but its agent's meters at the same place as the others'.
        var granit = Assert.Single(rows, r => r.Name == "Granit");
        Assert.Null(granit.Dot);
        Assert.True(granit.Meters.Left - granit.CellLeft <= rows[0].Meters.Left - rows[0].CellLeft + 8, "the never-started row's meters start about where the others' do");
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
