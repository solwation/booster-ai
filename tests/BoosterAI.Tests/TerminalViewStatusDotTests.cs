using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The status dot with its working arc (#432) at the far left of the terminal view's headers: the 1-pane header and every pane header
/// in multi-pane mode show the shown tab's <see cref="StatusDotView"/> (the same control, readings, accessible name and status tooltip
/// as the tab's row in the main window), follow a pane's tab switch, are absent in an empty pane and leave the rest of the header in place.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewStatusDotTests : IDisposable
{
    private const long Gib = 1L << 30;
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-dot").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewStatusDotTests()
    {
        ConfigStore.UseFile(System.IO.Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    /// <summary>Atlas works on CPU (blue arc), Boreal on memory (orange arc), Cirrus on GPU (purple arc).</summary>
    private static MainViewModel Session(string layout = TerminalLayout.SingleId)
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = layout,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Model = "standard", Enabled = true },
                new() { Name = "Cirrus", Directory = "/srv/cirrus", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
            ],
        });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        }
        vm.Tabs[0].SetCpuLevel(CpuLevel.High, 3.1, Gib);
        vm.Tabs[1].SetCpuLevel(CpuLevel.Low, 0.2, 6 * Gib, memoryHigh: true);
        vm.Tabs[2].SetCpuLevel(CpuLevel.Low, 0.12, Gib, gpuShare: 0.7, gpuHigh: true);
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Running, null, activity: Activity.Working);
        return vm;
    }

    private sealed record Dot(bool Visible, object? Context, string? Name, bool HasPeekTip, bool Spinner, IBrush? ArcBrush);

    private static Dot Read(Control header)
    {
        var host = header.FindControl<Control>("StatusDotHost")!;
        // An empty pane's hidden host may not have laid out its dot: it then has no arc to read.
        var arc = host.GetVisualDescendants().OfType<Path>().FirstOrDefault(p => p.Classes.Contains("status-spin"));
        return new Dot(host.IsVisible, host.DataContext, AutomationProperties.GetName(host),
            ToolTip.GetTip(host) is ToolTip { Content: StatusPeekView }, arc?.IsVisible == true, arc?.Stroke);
    }

    [Fact]
    public void SingleHeaderShowsTheTabsStatusDotWithItsArcNameAndTooltip()
    {
        var (dot, tab) = UiSession.Run(() =>
        {
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                return (Read(window.TerminalViewControl.PaneViews[0]), vm.Tabs[0]);
            }
            finally { window.Close(); }
        });
        Assert.True(dot.Visible);
        Assert.Same(tab, dot.Context);
        Assert.Equal(tab.StatusActionName, dot.Name);
        Assert.True(dot.HasPeekTip);
        Assert.True(dot.Spinner);
        Assert.Equal(ThemeBrushes.Get("ResourceCpuBrush"), dot.ArcBrush);
    }

    [Fact]
    public void EachPaneShowsItsOwnTabsArcAndAnEmptyPaneHasNoDot()
    {
        var (dots, names, cpu, memory, gpu) = UiSession.Run(() =>
        {
            var vm = Session(TerminalLayout.Grid2x2Id);
            // Cirrus is not running, so the fourth pane stays empty.
            vm.Tabs[2].SetState(TabState.Closed, null);
            vm.Tabs[2].SetCpuLevel(CpuLevel.Low, 0.12, Gib, gpuShare: 0.7, gpuHigh: true);
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var panes = window.TerminalViewControl.PaneViews;
                return (panes.Select(Read).ToArray(), vm.Tabs.Select(t => t.StatusActionName).ToArray(),
                    ThemeBrushes.Get("ResourceCpuBrush"), ThemeBrushes.Get("ResourceMemoryBrush"), ThemeBrushes.Get("ResourceGpuBrush"));
            }
            finally { window.Close(); }
        });
        Assert.True(dots[0].Visible);
        Assert.Equal(names[0], dots[0].Name);
        Assert.Equal(cpu, dots[0].ArcBrush);
        Assert.True(dots[1].Visible);
        Assert.Equal(names[1], dots[1].Name);
        Assert.Equal(memory, dots[1].ArcBrush);
        Assert.True(dots[0].HasPeekTip && dots[1].HasPeekTip);
        // Empty panes: no tab, no dot (and no neighbour's state).
        Assert.All(dots.Skip(2), d => Assert.False(d.Visible));
        Assert.All(dots.Skip(2), d => Assert.Null(d.Context));
    }

    [Fact]
    public void PaneDotFollowsTheTabShownInThePaneAndItsLiveReadings()
    {
        var r = UiSession.Run(() =>
        {
            var vm = Session(TerminalLayout.SplitHId);
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var before = Read(window.TerminalViewControl.PaneViews[0]);
                window.SwitchPaneTab(0, vm.Tabs[2]);
                Dispatcher.UIThread.RunJobs();
                var switched = Read(window.TerminalViewControl.PaneViews[0]);
                var switchedName = vm.Tabs[2].StatusActionName;
                // A new reading of the shown tab reaches the pane's dot without reopening the view (same readings as the main window).
                vm.Tabs[2].SetCpuLevel(CpuLevel.High, 3.0, Gib);
                Dispatcher.UIThread.RunJobs();
                var updated = Read(window.TerminalViewControl.PaneViews[0]);
                vm.Tabs[2].SetState(TabState.Running, null, activity: Activity.Idle);
                Dispatcher.UIThread.RunJobs();
                var idle = Read(window.TerminalViewControl.PaneViews[0]);
                return (before, switched, switchedName, updated, idle, vm.Tabs[0], vm.Tabs[2],
                    ThemeBrushes.Get("ResourceGpuBrush"), ThemeBrushes.Get("ResourceCpuBrush"));
            }
            finally { window.Close(); }
        });
        Assert.Same(r.Item6, r.before.Context);
        Assert.Same(r.Item7, r.switched.Context);
        Assert.Equal(r.switchedName, r.switched.Name);
        Assert.Equal(r.Item8, r.switched.ArcBrush);
        Assert.Equal(r.Item9, r.updated.ArcBrush);
        Assert.True(r.updated.Spinner);
        Assert.False(r.idle.Spinner);
        Assert.True(r.idle.Visible);
    }

    [Theory]
    [InlineData(TerminalLayout.SingleId, 1400, 860)]
    [InlineData(TerminalLayout.SplitHId, 1400, 860)]
    [InlineData(TerminalLayout.Grid3x2Id, 1900, 1100)]
    public void DotSitsBetweenHandleAndTitleOrLeftOfTheStripeWithoutOverlappingOrClippingTheHeader(string layout, int width, int height)
    {
        var failures = UiSession.Run(() =>
        {
            var vm = Session(layout);
            var window = new MainWindow(vm) { Width = width, Height = height };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var problems = new List<string>();
                IEnumerable<Control> headers = layout == TerminalLayout.SingleId
                    ? [window.TerminalViewControl.PaneViews[0]]
                    : window.TerminalViewControl.PaneViews.Where(p => p.Model is not null);
                foreach (var header in headers)
                {
                    Rect At(string name)
                    {
                        var c = header.FindControl<Control>(name)!;
                        var p = c.TranslatePoint(default, window)!.Value;
                        return new Rect(p, c.Bounds.Size);
                    }
                    var dot = At("StatusDotHost");
                    var title = At("TabSwitch");
                    var agent = At("AgentButton");
                    var context = At("MoreButton");
                    if (dot.Width < 16 || dot.Height < 16) problems.Add($"{layout}: dot clipped to {dot.Size}");
                    // 1 pane: dot, then the colour stripe. #649, #662: in multi-pane layouts the drag handle carries the tab colour
                    // in place of the stripe and comes first: handle, dot, tab name.
                    var gripShown = header.FindControl<Control>("PaneGrip")!.IsVisible;
                    if (gripShown == header.FindControl<Control>("TitleColor")!.IsVisible) problems.Add($"{layout}: handle and stripe both {(gripShown ? "shown" : "hidden")}");
                    var first = gripShown ? At("PaneGrip") : dot;
                    var second = gripShown ? dot : At("TitleColor");
                    if (first.Right > second.Left) problems.Add($"{layout}: {first} overlaps {second}");
                    if (second.Right > title.Left) problems.Add($"{layout}: {second} overlaps the tab name");
                    if (title.Right > agent.Left) problems.Add($"{layout}: tab name overlaps agent");
                    if (agent.Right > context.Left) problems.Add($"{layout}: agent overlaps the ⋮ button");
                    if (Math.Abs(first.Center.Y - second.Center.Y) > 1) problems.Add($"{layout}: dot and colour not centred ({first.Center.Y} vs {second.Center.Y})");
                    var frame = header;
                    var frameLeft = frame.TranslatePoint(default, window)!.Value.X;
                    var frameRight = frameLeft + frame.Bounds.Width;
                    if (first.Left < frameLeft - 0.5) problems.Add($"{layout}: header content left of its header");
                    if (context.Right > frameRight + 0.5) problems.Add($"{layout}: ⋮ button pushed out of the header");
                }
                return problems;
            }
            finally { window.Close(); }
        });
        Assert.Empty(failures);
    }

    /// <summary>#662: in a multi-pane layout the drag handle comes before the status dot, in its grid column and in the Tab order; with
    /// one pane the handle is hidden and the dot leads the header.</summary>
    [Fact]
    public void HandleComesBeforeTheStatusDotInColumnAndTabOrder()
    {
        var r = UiSession.Run(() =>
        {
            var vm = Session(TerminalLayout.SplitHId);
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var pane = window.TerminalViewControl.PaneViews[0];
                var grip = pane.GripControl;
                var dot = pane.FindControl<Control>("StatusDotHost")!;
                static int Column(Control c) => Grid.GetColumn(c.Parent is StackPanel s ? s : c);
                var afterGrip = Avalonia.Input.KeyboardNavigationHandler.GetNext(grip, Avalonia.Input.NavigationDirection.Next);
                var beforeDot = Avalonia.Input.KeyboardNavigationHandler.GetNext(dot, Avalonia.Input.NavigationDirection.Previous);
                var multi = (grip.IsVisible, dot.IsVisible, gripColumn: Column(grip), dotColumn: Column(dot), afterGrip, beforeDot, grip, dot);
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Dispatcher.UIThread.RunJobs();
                var single = window.TerminalViewControl.PaneViews[0];
                return (multi, singleGrip: single.GripControl.IsVisible, singleDot: single.FindControl<Control>("StatusDotHost")!.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.True(r.multi.Item1);
        Assert.True(r.multi.Item2);
        Assert.True(r.multi.gripColumn < r.multi.dotColumn, $"handle column {r.multi.gripColumn} not before dot column {r.multi.dotColumn}");
        Assert.Same(r.multi.dot, r.multi.afterGrip);
        Assert.Same(r.multi.grip, r.multi.beforeDot);
        Assert.False(r.singleGrip);
        Assert.True(r.singleDot);
    }
}
