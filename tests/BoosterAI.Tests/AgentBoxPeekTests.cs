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
                    // The row actions (Start, ↻, Continue) to the right of the meters.
                    var actions = row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.GetVisualAncestors().Contains(cell)
                        && b is not StatusPeekButton).Select(b => Of(b)!.Value.X).DefaultIfEmpty(double.MaxValue).Min();
                    return (tab.Name, BoxBars: boxBars, GapAbove: gapAbove, GapBelow: gapBelow, BoxHeight: box.Bounds.Height, RowHeight: row.Bounds.Height,
                        Meters: metersBox, CellLeft: cellLeft, CellRight: cellLeft + cell.Bounds.Width, Dot: dot, Text: text, Actions: actions);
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
            if (r.Dot is { } dot) Assert.True(r.Meters.Left >= dot.Right && r.Meters.Top >= dot.Bottom, $"{at}: meters {r.Meters} meet the dot {dot}");
            if (r.Text is { } text)
            {
                Assert.True(text.Top >= room, $"{at}: the share's text {text} {text.Top} px from the row's top");
                Assert.True(r.Meters.Top >= text.Bottom - 4 && Math.Abs(r.Meters.Left - text.Left) <= 1, $"{at}: meters {r.Meters} not under the share {text}");
            }
        });
        // Granit never started: no dot, but its agent's meters at the same place as the others'.
        var granit = Assert.Single(rows, r => r.Name == "Granit");
        Assert.Null(granit.Dot);
        Assert.All(rows, r => Assert.Equal(rows[0].Meters.Left - rows[0].CellLeft, r.Meters.Left - r.CellLeft, 1));
    }
}
