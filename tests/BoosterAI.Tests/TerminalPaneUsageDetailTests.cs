using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #482: a terminal pane header's status dot (with its working arc) and usage meters open the same usage detail page as the main page's
/// status and usage columns, for the pane's tab, at resource history and quota part respectively, by pointer and by Enter/Space. The page
/// shows over the open terminal view, which waits behind it with the same panes (models, sessions) and layout; Tillbaka, Esc and
/// Backspace bring it back with the same pane focused.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalPaneUsageDetailTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-pane-usage").FullName;
    private readonly string _language = Loc.Language;

    public TerminalPaneUsageDetailTests()
    {
        ConfigStore.UseFile(System.IO.Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Session(string layout)
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = layout,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Model = "standard", Enabled = true },
            ],
        });
        vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Available));
        vm.ShowSampleLimitsForAll();
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetCpuLevel(CpuLevel.High, 2.5, 1L << 30);
            tab.SetState(TabState.Running, null, activity: Activity.Working);
        }
        return vm;
    }

    private static T Run<T>(string layout, Func<MainWindow, MainViewModel, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Session(layout);
        var window = new MainWindow(vm) { Width = 1400, Height = 860 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            return work(window, vm);
        }
        finally { window.Close(); }
    });

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Visual v)
    {
        var at = v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Settle();
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Settle();
    }

    private static TerminalPaneView PaneOf(MainWindow window, TabViewModel tab) =>
        window.TerminalViewControl.PaneViews.Single(p => p.Model?.Tab == tab);

    private static StatusPeekButton Dot(TerminalPaneView pane) => pane.FindControl<StatusPeekButton>("StatusDotHost")!;
    private static StatusPeekButton Meters(TerminalPaneView pane) => pane.FindControl<StatusPeekButton>("UsageCell")!;
    private static UsageDetailView Page(Window w) => w.GetVisualDescendants().OfType<UsageDetailView>().Single();
    private static bool MainPageShown(Window w) => w.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "MainPage").IsVisible;

    private static bool FocusInside(MainWindow window, Visual pane) =>
        window.FocusManager!.GetFocusedElement() is Visual focused && (ReferenceEquals(focused, pane) || pane.IsVisualAncestorOf(focused));

    [Theory]
    [InlineData(TerminalLayout.SingleId, false)]
    [InlineData(TerminalLayout.SplitHId, false)]
    [InlineData(TerminalLayout.SplitHId, true)]
    public void ADotClickOpensTheTabsResourceHistoryAndBackRestoresTheTerminalView(string layout, bool otherPane)
    {
        var problems = Run(layout, (window, vm) =>
        {
            var log = new List<string>();
            var target = otherPane ? vm.Tabs[1] : vm.Tabs[0];
            var layoutBefore = window.EffectiveTerminalLayout.Id;
            var models = window.TerminalPaneModels.ToList();
            var pane = PaneOf(window, target);
            var paneIndex = pane.PaneIndex;
            if (!Dot(pane).IsEffectivelyVisible) log.Add("dot hidden");

            Click(window, Dot(pane));
            if (window.UsageDetailTab != target) log.Add($"opened {window.UsageDetailTab?.Name ?? "nothing"}");
            if (window.UsageDetailModel?.ShowResourceHistory != true) log.Add("not the resource history");
            if (!Page(window).IsVisible || window.TerminalViewControl.IsVisible || MainPageShown(window)) log.Add("wrong page visible");
            if (!window.TerminalBehindUsagePage) log.Add("terminal view not waiting");
            if (!models.SequenceEqual(window.TerminalPaneModels)) log.Add("panes replaced while the page shows");
            if (ToolTip.GetTip(Page(window).FindControl<Button>("BackButton")!) as string != Loc.Get("usage.detail.back.terminal.tip"))
                log.Add("Tillbaka's tip does not name the terminal view");

            Click(window, Page(window).FindControl<Button>("BackButton")!);
            if (window.UsageDetailTab is not null || Page(window).IsVisible) log.Add("page still open");
            if (!window.TerminalViewControl.IsVisible || MainPageShown(window)) log.Add("terminal view not back");
            if (window.TerminalBehindUsagePage) log.Add("still marked as waiting");
            if (window.EffectiveTerminalLayout.Id != layoutBefore) log.Add($"layout {window.EffectiveTerminalLayout.Id} != {layoutBefore}");
            if (!models.SequenceEqual(window.TerminalPaneModels)) log.Add("panes replaced on return");
            if (window.TerminalViewTab != target) log.Add($"focused tab {window.TerminalViewTab?.Name}");
            if (window.TerminalViewControl.FocusedPaneIndex != paneIndex) log.Add("another pane focused");
            if (!FocusInside(window, window.TerminalViewControl.PaneViews[paneIndex])) log.Add("keyboard not in the pane");
            return log;
        });
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData(TerminalLayout.SingleId)]
    [InlineData(TerminalLayout.SplitHId)]
    public void TheMetersOpenTheQuotaPartAndEscReturns(string layout)
    {
        var (tab, resources, back, sameModels) = Run(layout, (window, vm) =>
        {
            var target = window.TerminalViewControl.PaneViews.Last(p => p.Model is not null).Model!.Tab!;
            var models = window.TerminalPaneModels.ToList();
            var meters = Meters(PaneOf(window, target));
            Assert.True(meters.IsEffectivelyVisible);
            Click(window, meters);
            var opened = (window.UsageDetailTab, window.UsageDetailModel?.ShowResourceHistory);
            Press(window, Key.Escape, PhysicalKey.Escape);
            return (opened.UsageDetailTab == target, opened.ShowResourceHistory,
                window.TerminalViewControl.IsVisible && window.UsageDetailTab is null && window.TerminalViewTab == target,
                models.SequenceEqual(window.TerminalPaneModels));
        });
        Assert.True(tab);
        Assert.False(resources);
        Assert.True(back);
        Assert.True(sameModels);
    }

    [Theory]
    [InlineData(true, Key.Enter, PhysicalKey.Enter)]
    [InlineData(true, Key.Space, PhysicalKey.Space)]
    [InlineData(false, Key.Enter, PhysicalKey.Enter)]
    public void KeyboardActivationOpensThePageAndBackspaceReturnsTheFocusToTheButton(bool dot, Key key, PhysicalKey physical)
    {
        var (tab, resources, focusBack) = Run(TerminalLayout.SplitHId, (window, vm) =>
        {
            var pane = PaneOf(window, vm.Tabs[1]);
            var target = dot ? Dot(pane) : Meters(pane);
            Assert.True(target.Focus(NavigationMethod.Tab));
            Settle();
            Press(window, key, physical);
            var opened = (window.UsageDetailTab, window.UsageDetailModel?.ShowResourceHistory);
            Press(window, Key.Back, PhysicalKey.Backspace);
            return (opened.UsageDetailTab == vm.Tabs[1], opened.ShowResourceHistory,
                ReferenceEquals(window.FocusManager!.GetFocusedElement(), target) && window.TerminalViewTab == vm.Tabs[1]);
        });
        Assert.True(tab);
        Assert.Equal(dot, resources);
        Assert.True(focusBack);
    }

    [Fact]
    public void TheHeaderButtonsSayWhatTheyDoAndShowTheHand()
    {
        var (names, helps, cursors, tips) = Run(TerminalLayout.SingleId, (window, vm) =>
        {
            var pane = PaneOf(window, vm.Tabs[0]);
            StatusPeekButton[] buttons = [Dot(pane), Meters(pane)];
            return (buttons.Select(b => AutomationProperties.GetName(b) ?? "").ToArray(),
                buttons.Select(b => AutomationProperties.GetHelpText(b) ?? "").ToArray(),
                buttons.Select(b => b.Cursor?.ToString() ?? "").ToArray(),
                buttons.All(b => ToolTip.GetTip(b) is ToolTip { Content: StatusPeekView } && b.Focusable && b.IsTabStop));
        });
        Assert.All(names, n => Assert.False(string.IsNullOrWhiteSpace(n)));
        Assert.Equal([Loc.Get("resource.history.status.help"), Loc.Get("usage.cell.help")], helps);
        Assert.All(cursors, c => Assert.Contains("Hand", c));
        Assert.True(tips);
    }

    [Fact]
    public void WhenTheTerminalViewClosesBehindThePageBackLeadsToTheMainPage()
    {
        var (pageStays, back) = Run(TerminalLayout.SingleId, (window, vm) =>
        {
            Click(window, Dot(PaneOf(window, vm.Tabs[0])));
            // Boreal's usage page over the view of Atlas: then Atlas, the view's only tab, goes away.
            window.OpenUsageDetail(vm.Tabs[1], null, NavigationMethod.Pointer, showResourceHistory: true);
            Settle();
            vm.Tabs.Remove(vm.Tabs[0]);
            Settle();
            var stays = Page(window).IsVisible && window.UsageDetailTab == vm.Tabs[0] && !window.TerminalBehindUsagePage && !MainPageShown(window);
            Click(window, Page(window).FindControl<Button>("BackButton")!);
            return (stays, MainPageShown(window) && !window.TerminalViewControl.IsVisible && !Page(window).IsVisible);
        });
        Assert.True(pageStays);
        Assert.True(back);
    }
}
