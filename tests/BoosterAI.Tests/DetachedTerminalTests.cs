using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Terminal panes in windows of their own (#761): detaching, coming back, and the detached window's own layout.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class DetachedTerminalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-detached").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _hider = TerminalHider.Supported;

    public DetachedTerminalTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalHider.Supported = true;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalHider.Supported = _hider;
        TestFolder.Delete(_root);
    }

    private MainViewModel Session(string layout, int running = 4)
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        string[] names = ["Atlas", "Boreal", "Cirrus", "Delta"];
        var vm = new MainViewModel(new AppConfig
        {
            ShowWsl = false, Notifications = false, TerminalLayout = layout,
            Tabs = names.Select(n => new TabConfig { Id = "t-" + n, Name = n, Directory = "/srv/" + n, Llm = "claude", Enabled = true }).ToList(),
        });
        vm.ShowNotification = (_, _, _) => { };
        vm.TerminalHider.Find = _ => 0;
        for (var i = 0; i < running; i++)
        {
            var id = "tab" + (i + 1);
            File.WriteAllText(Path.Combine(session.Directory, id + ".log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
            File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)), new MirrorHeader("s-" + id, 0, 80, 24, false, null, 0).Format() + names[i]);
            var tab = vm.Tabs[i];
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.Track(id);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.TerminalViewControl.Tick();
            foreach (var detached in window.DetachedWindows.ToList()) { detached.UpdateLayout(); detached.View.Tick(); }
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private void Run(string layout, Action<MainWindow, MainViewModel> test, int running = 4, bool open = true) => UiSession.Run(() =>
    {
        var vm = Session(layout, running);
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.OpenPaneShell = (shell, distro) => TerminalViewModel.ForShell(shell, distro, sample: true);
        window.Show();
        try
        {
            if (open) window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            test(window, vm);
        }
        finally { window.Close(); }
        Assert.Empty(window.DetachedWindows);
    });

    private static string?[] Names(IEnumerable<TerminalViewModel?> panes) => panes.Select(m => m?.Title).ToArray();

    private static DetachedTerminalWindow Detach(MainWindow window, int index)
    {
        var item = window.TerminalViewControl.PaneViews[index].DetachMenuItem;
        Assert.True(item.IsVisible);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Settle(window);
        return window.DetachedWindows[^1];
    }

    [Fact]
    public void DetachingAPaneMovesItsModelWithItsScreenAndLeavesTheOtherPanes() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var model = window.TerminalPaneModels[1]!;
        Assert.True(model.HasMirror);
        var detached = Detach(window, 1);

        Assert.True(detached.IsVisible);
        Assert.Null(detached.Owner);
        Assert.Same(model, Assert.Single(detached.Panes));
        Assert.Same(model, detached.View.FocusedPaneView!.Model);
        Assert.True(model.HasMirror);
        Assert.True(model.OwnsSize);
        Assert.Equal("Boreal – BoosterAI", detached.Title);
        Assert.Equal(["Atlas", null, "Cirrus", "Delta"], Names(window.TerminalPaneModels));
        Assert.False(detached.View.FindControl<Button>("BackButton")!.IsVisible);
        Assert.False(detached.View.PaneViews[0].DetachMenuItem.IsVisible); // it is alone in its window already
        Assert.Equal("", ConfigStore.Load().TerminalPaneTabs[1]);

        vm.Tabs[1].Name = "Borealis";
        Assert.Equal("Borealis – BoosterAI", detached.Title);
    });

    private static Point Center(Visual control, Visual root) =>
        control.TranslatePoint(new(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;

    /// <summary>#771: real pointer events, so the capture and the release outside the window are exercised.</summary>
    [Fact]
    public void DraggingAPaneOutOfTheWindowOpensItThereInItsOwn() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var view = window.TerminalViewControl;
        var model = window.TerminalPaneModels[1]!;
        var outside = new Point(window.ClientSize.Width + 150, 300);
        window.MouseDown(Center(view.PaneViews[1].GripControl, window), MouseButton.Left);
        window.MouseMove(Center(view.PaneViews[2], window));
        Assert.True(view.PaneViews[2].IsDropTargetShown);
        window.MouseMove(outside);
        Assert.False(view.PaneViews[2].IsDropTargetShown);
        Assert.True(view.PaneViews[1].IsDropTargetShown);
        var screen = window.PointToScreen(outside);
        window.MouseUp(outside, MouseButton.Left);
        Settle(window);
        var detached = Assert.Single(window.DetachedWindows);
        Assert.Same(model, Assert.Single(detached.Panes));
        Assert.Null(window.TerminalPaneModels[1]);
        Assert.Null(view.DraggedPaneIndex);
        Assert.DoesNotContain(view.PaneViews, p => p.IsDragSource || p.IsDropTargetShown);
        var area = (window.Screens.ScreenFromPoint(screen) ?? window.Screens.Primary)!.WorkingArea;
        Assert.InRange(detached.Position.X, area.X, Math.Max(area.X, screen.X));
        Assert.InRange(detached.Position.Y, area.Y, Math.Max(area.Y, screen.Y));

        // The same from a detached window with two panes.
        detached.SetLayout(TerminalLayout.SplitHId);
        detached.SwitchPane(1, vm.Tabs[0]);
        Settle(window);
        // Past the main window too: the headless platform puts every window at the same screen origin (#772).
        outside = new Point(Math.Max(detached.ClientSize.Width, window.ClientSize.Width) + 100, 200);
        detached.MouseDown(Center(detached.View.PaneViews[1].GripControl, detached), MouseButton.Left);
        detached.MouseMove(outside);
        detached.MouseUp(outside, MouseButton.Left);
        Settle(window);
        Assert.Equal(2, window.DetachedWindows.Count);
        Assert.Equal([vm.Tabs[0]], window.DetachedWindows[1].Panes.Select(m => m?.Tab));
    });

    [Fact]
    public void EscapeAnEmptyPaneAndADropInsideTheWindowOpenNoWindow() => Run(TerminalLayout.Grid2x2Id, (window, _) =>
    {
        var view = window.TerminalViewControl;
        var outside = new Point(window.ClientSize.Width + 150, 300);
        var before = window.TerminalPaneModels.ToList();
        window.MouseDown(Center(view.PaneViews[0].GripControl, window), MouseButton.Left);
        window.MouseMove(outside);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.Null(view.DraggedPaneIndex);
        window.MouseUp(outside, MouseButton.Left);
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Equal(before, window.TerminalPaneModels);

        // The fourth pane is empty: it stays, and says nothing.
        window.MouseDown(Center(view.PaneViews[3].GripControl, window), MouseButton.Left);
        window.MouseMove(outside);
        Assert.False(view.PaneViews[3].IsDropTargetShown);
        window.MouseUp(outside, MouseButton.Left);
        Settle(window);
        Assert.Empty(window.DetachedWindows);

        window.MouseDown(Center(view.PaneViews[0].GripControl, window), MouseButton.Left);
        window.MouseMove(Center(view.PaneViews[3], window));
        window.MouseUp(Center(view.PaneViews[3], window), MouseButton.Left);
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Equal([null, before[1], before[2], before[0]], window.TerminalPaneModels);
    }, running: 3);

    [Fact]
    public void DetachingTheOnlyPaneGoesBackToTheMainPageAndTheRowBringsTheWindowForward() => Run(TerminalLayout.SingleId, (window, vm) =>
    {
        var detached = Detach(window, 0);
        Assert.False(window.TerminalViewControl.IsVisible);
        Assert.Null(window.TerminalViewTab);

        window.OpenTerminalView(vm.Tabs[0]); // the row, or a notification
        Settle(window);
        Assert.False(window.TerminalViewControl.IsVisible);
        Assert.Same(detached, Assert.Single(window.DetachedWindows));

        // Ctrl+Tab from the main page and through the tabs never brings it into the main window.
        for (var i = 0; i < 4; i++)
        {
            window.StepTerminalView(1);
            Settle(window);
            Assert.NotEqual("Atlas", window.TerminalViewTab?.Name);
        }
    });

    [Fact]
    public void LayoutChangesAndReopeningLeaveADetachedTabInItsWindow() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var detached = Detach(window, 1);
        window.SetTerminalLayout(TerminalLayout.SplitHId);
        Settle(window);
        window.SetTerminalLayout(TerminalLayout.Grid3x2Id);
        Settle(window);
        Assert.DoesNotContain("Boreal", Names(window.TerminalPaneModels));
        window.CloseTerminalView();
        window.OpenTerminalView(vm.Tabs[0]);
        Settle(window);
        Assert.DoesNotContain("Boreal", Names(window.TerminalPaneModels));
        Assert.Equal(["Boreal"], Names(detached.Panes));
    });

    [Fact]
    public void ClosingTheWindowFillsAnEmptyPaneOrLeavesTheAgentInTheBackground() => Run(TerminalLayout.SplitHId, (window, vm) =>
    {
        var detached = Detach(window, 1);
        var model = detached.Panes[0]!;
        detached.Close();
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Same(model, window.TerminalPaneModels[1]);
        Assert.Same(model, window.TerminalViewControl.PaneViews[1].Model);
        Assert.Equal("t-Boreal", ConfigStore.Load().TerminalPaneTabs[1]);

        // No empty pane: what the panes show stays, and the agent runs on.
        detached = Detach(window, 1);
        window.SwitchPaneTab(1, vm.Tabs[2]);
        Settle(window);
        detached.Close();
        Settle(window);
        Assert.Equal(["Atlas", "Cirrus"], Names(window.TerminalPaneModels));
        Assert.True(vm.Tabs[1].HasOpenTerminal);
        window.SwitchPaneTab(1, vm.Tabs[1]);
        Assert.Equal(["Atlas", "Boreal"], Names(window.TerminalPaneModels));
    });

    [Fact]
    public void PickingTheTabInAMainPaneTakesItBackAndClosesTheWindow() => Run(TerminalLayout.SplitHId, (window, vm) =>
    {
        var detached = Detach(window, 1);
        var model = detached.Panes[0]!;
        var picker = window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("TabSwitch")!;
        picker.SelectedItem = picker.Items.OfType<PaneTabChoice>().Single(c => c.Tab == vm.Tabs[1]);
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.False(detached.IsVisible);
        Assert.Same(model, window.TerminalPaneModels[0]);
        Assert.True(model.HasMirror);
    });

    [Fact]
    public void ADetachedShellComesBackFromTheBackgroundWithTerminal() => Run(TerminalLayout.SplitHId, (window, vm) =>
    {
        window.ShowPaneShell(1, PaneShellSession.Choices[0]);
        Settle(window);
        var shell = window.TerminalPaneModels[1]!;
        shell.Send("x");
        var detached = Detach(window, 1);
        window.SwitchPaneTab(1, vm.Tabs[1]);
        detached.Close();
        Settle(window);
        Assert.Same(shell, Assert.Single(window.BackgroundShells));
        window.ShowPaneShell(0, PaneShellSession.Choices[0]);
        Assert.Same(shell, window.TerminalPaneModels[0]);
        Assert.Empty(window.BackgroundShells);
    });

    [Fact]
    public void AWslRestartReopensADetachedShell() => Run(TerminalLayout.SplitHId, (window, vm) =>
    {
        window.ShowPaneShell(1, PaneShell.WSL, sample: true);
        var detached = Detach(window, 1);
        var before = detached.Panes[0];
        window.MaintenanceReopenShell = (shell, distro) => TerminalViewModel.ForShell(shell, distro, sample: true);
        vm.MaintenanceRestart.Offer("Ubuntu");
        Assert.False(vm.MaintenanceRestart.ExternalIdle());
        vm.MaintenanceRestart.Persist();
        Assert.Empty(vm.MaintenanceRestart.RestoreShells());
        Assert.NotSame(before, Assert.Single(detached.Panes));
        Assert.True(detached.Panes[0]!.IsShell);
    });

    [Fact]
    public void ATurnedOffOrRemovedTabEmptiesItsPaneAndTheWindowClosesWithTheLastOne() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var detached = Detach(window, 1);
        detached.SetLayout(TerminalLayout.SplitVId);
        detached.SwitchPane(1, vm.Tabs[2]);
        Settle(window);
        Assert.Equal(["Boreal", "Cirrus"], Names(detached.Panes));
        vm.Tabs.Remove(vm.Tabs[2]);
        Settle(window);
        Assert.Equal(["Boreal", null], Names(detached.Panes));
        window.TurnOffFromPane(vm.Tabs[1]);
        Settle(window);
        Assert.False(vm.Tabs[1].Enabled);
        Assert.Empty(window.DetachedWindows);
    });

    [Fact]
    public void TheWindowHasItsOwnLayoutAndTakesTabsFromOtherWindows() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var first = Detach(window, 0);
        var second = Detach(window, 1);
        first.Width = 1500;
        first.Height = 900;
        Settle(window);
        var choices = first.View.BuildLayoutChoices();
        Assert.Equal(TerminalLayout.All.Count, choices.Count);
        Assert.True(choices.Single(c => c.Id == TerminalLayout.Grid2x2Id).IsEnabled);

        first.SetLayout(TerminalLayout.Grid2x2Id);
        Settle(window);
        Assert.Equal(["Atlas", null, null, null], Names(first.Panes)); // new panes wait for a pick
        Assert.Equal(TerminalLayout.Grid2x2Id, vm.TerminalLayout);
        Assert.True(first.View.PaneViews[0].DetachMenuItem.IsVisible);
        var fromMain = window.TerminalPaneModels[2];
        first.SwitchPane(1, vm.Tabs[2]);
        first.SwitchPane(3, vm.Tabs[1]);
        Settle(window);
        Assert.Same(fromMain, first.Panes[1]);
        Assert.Equal(["Atlas", "Cirrus", null, "Boreal"], Names(first.Panes));
        Assert.False(second.IsVisible);
        Assert.Same(first, Assert.Single(window.DetachedWindows));
        Assert.Equal([null, null, null, "Delta"], Names(window.TerminalPaneModels));

        // Picking a tab the window already shows swaps, as in the main window.
        first.SwitchPane(0, vm.Tabs[1]);
        Assert.Equal(["Boreal", "Cirrus", null, "Atlas"], Names(first.Panes));

        // Fewer panes: the focused one stays, the rest go to the main window's empty panes.
        first.View.SetFocusedPane(3, focusKeyboard: false);
        first.SetLayout(TerminalLayout.SingleId);
        Settle(window);
        Assert.Equal(["Atlas"], Names(first.Panes));
        Assert.Equal(TerminalLayout.Grid2x2Id, vm.TerminalLayout);
        Assert.Equal(["Boreal", "Cirrus", null, "Delta"], Names(window.TerminalPaneModels));
    });

    [Fact]
    public void DetachedIssueflowUsesAllButTheSharedWindowEdgesAfterResize() => Run(TerminalLayout.Grid2x2Id, (window, _) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var detached = Detach(window, 3);
        detached.Width = 920;
        detached.Height = 600;
        Settle(window);

        Assert.True(detached.ShowsIssueflow);
        var size = detached.ZoomContent!.Bounds.Size;
        Assert.Equal(new Rect(TerminalLayout.WindowEdge, TerminalLayout.WindowEdge,
            size.Width - TerminalLayout.WindowHorizontalPadding, size.Height - TerminalLayout.WindowVerticalPadding),
            detached.View.Bounds);
    });

    [Fact]
    public void DetachedSummariesShareTextButExpandIndependentlyOfTheMainPage() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var first = Detach(window, 3);
        var second = Detach(window, 0);
        window.CloseTerminalView();
        var view = Assert.IsType<IssueflowView>(first.View.PaneViews[0].FindControl<Decorator>("IssueflowHost")!.Child);
        var page = new IssueflowBrowser(_ => { });
        view.FindControl<Decorator>("Browser")!.Child = page;
        second.Width = second.MinWidth;
        Settle(window);
        var pane = first.View.PaneViews[0];
        var before = pane.Bounds;
        Assert.False(first.Summary.IsVisible);

        vm.ShowSampleMonitor(compact: true);
        vm.CloseMonitorSummary();
        Settle(window);
        Assert.False(vm.ShowMonitorStrip);
        foreach (var host in new[] { first, second })
        {
            Assert.True(host.Summary.IsEffectivelyVisible);
            Assert.Equal(vm.MonitorSummary, host.Summary.Summary.Text);
            var card = NativeCutouts.In(host.Summary.Frame, host)!.Value;
            Assert.True(card.Width > 0);
            Assert.True(card.Right <= NativeCutouts.In(host.View.TopRightControls, host)!.Value.Left);
        }
        Assert.Equal(before, pane.Bounds);
        Assert.Empty(page.Holes);
        vm.ShowSampleMonitor(longText: true);
        vm.CloseMonitorSummary();
        Settle(window);
        Assert.Equal(vm.MonitorSummary, first.Summary.Summary.Text);
        Assert.Equal(vm.MonitorSummary, second.Summary.Summary.Text);

        first.MouseMove(NativeCutouts.In(first.Summary.Frame, first)!.Value.Center);
        Settle(window);
        Assert.True(first.Summary.SummaryScroll.IsVisible);
        Assert.False(second.Summary.SummaryScroll.IsVisible);
        Assert.False(vm.ShowMonitorStrip);
        Assert.NotEmpty(page.Holes);
        Assert.Equal(before, pane.Bounds);
        first.MouseMove(new Point(200, 400));
        Settle(window);
        Assert.Empty(page.Holes);
        second.View.SummaryButton.IsChecked = true;
        Settle(window);
        Assert.True(second.Summary.SummaryScroll.IsVisible);
        Assert.False(first.Summary.SummaryScroll.IsVisible);
        Assert.False(vm.ShowMonitorStrip);
        Assert.True(NativeCutouts.In(second.Summary.Close, second)!.Value.Right <=
            NativeCutouts.In(second.View.TopRightControls, second)!.Value.Left);
        vm.AssistantMonitorLine = false;
        Settle(window);
        Assert.False(first.Summary.IsVisible);
        Assert.False(second.Summary.IsVisible);
        Assert.Equal(before, pane.Bounds);
        vm.AssistantMonitorLine = true;
        Settle(window);
        Assert.True(first.Summary.IsVisible);
        second.Close();
        vm.AssistantMonitor = false;
        Settle(window);
        Assert.False(first.Summary.IsVisible);
        Assert.False(second.Summary.CountdownRunning);
        Assert.Null(second.Summary.DataContext);
    });

    [Fact]
    public void TheWindowGrowsForALayoutThatNeedsMoreRoomAndNeverShrinks() => Run(TerminalLayout.Grid2x2Id, (window, _) =>
    {
        var detached = Detach(window, 0);
        detached.Width = 700;
        detached.Height = 500;
        Settle(window);
        Assert.True(detached.View.BuildLayoutChoices().Single(c => c.Id == TerminalLayout.SplitHId).IsEnabled);
        detached.SetLayout(TerminalLayout.SplitHId);
        Settle(window);
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        var needed = TerminalLayout.MinWindowSize(TerminalLayout.Get(TerminalLayout.SplitHId), cellW, cellH);
        Assert.True(detached.Width + 0.5 >= needed.Width * detached.ZoomScale);
        Assert.True(TerminalLayout.Fits(detached.Layout, detached.View.AvailableSize(), cellW, cellH));
        var width = detached.Width;
        detached.SetLayout(TerminalLayout.SingleId);
        Assert.Equal(width, detached.Width);
    });

    /// <summary>#777: a question opens in the window that shows its tab, when that window is the active one.</summary>
    [Fact]
    public void AQuestionOpensInTheWindowThatShowsItsTab() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var detached = Detach(window, 1);
        var tab = detached.FocusedTab!;
        var active = false;
        detached.View.WindowActive = () => active;
        window.TerminalViewControl.WindowActive = () => true;
        tab.SetChannel(new TabChannelState(null, [new TabQuestion("q1", "Which branch?", ["main"], false, 1)], []));
        bool Open(TerminalView view) => view.FindControl<QuestionPanelView>("Questions")!.IsEffectivelyVisible;
        Settle(window);
        Assert.False(Open(detached.View));
        active = true;
        Settle(window);
        Assert.True(Open(detached.View));
        Assert.False(Open(window.TerminalViewControl));
        detached.Close();
        Settle(window);
    });

    /// <summary>
    /// #781: the Issueflow page's native window would lie over a question or the update window: the page hides while one shows, in the
    /// main window and in a window of its own, also when a drag ends or the pane changes meanwhile, and then comes back.
    /// </summary>
    [Fact]
    public void TheIssueflowPageHidesUnderAPopupOverThePanes() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        var view = window.TerminalViewControl;
        view.WindowActive = () => true;
        Settle(window);
        Assert.False(view.PaneViews[3].IsIssueflowCovered);

        static bool Open(TerminalView v) => v.FindControl<Grid>("QuestionLayer")!.IsVisible;
        static void Ask(TabViewModel tab, string? id) =>
            tab.SetChannel(new TabChannelState(null, id is null ? [] : [new TabQuestion(id, "Which branch?", ["main"], false, 1)], []));
        var tab = window.TerminalPaneModels[1]!.Tab!;
        Ask(tab, "q1");
        Settle(window);
        Assert.True(Open(view));
        Assert.True(view.PaneViews[3].IsIssueflowCovered);
        // A drag over the pane that ends does not bring the page back over the question.
        view.PaneViews[3].ShowDropTarget("x");
        view.PaneViews[3].ShowDropTarget(null);
        Assert.True(view.PaneViews[3].IsIssueflowCovered);
        // Nor does Issueflow moving to another pane.
        window.ShowPaneIssueflow(2);
        Settle(window);
        Assert.True(view.PaneViews[2].IsIssueflowCovered);
        // The question is gone: the page is back, unless a drag still draws over it.
        view.PaneViews[2].ShowDropTarget("x");
        Ask(tab, null);
        Settle(window);
        Assert.False(Open(view));
        Assert.True(view.PaneViews[2].IsIssueflowCovered);
        view.PaneViews[2].ShowDropTarget(null);
        Assert.False(view.PaneViews[2].IsIssueflowCovered);

        // The update window over the main window (SystemUpdateWindowTests checks that it says so).
        view.IsUnderWindowPopup = true;
        Assert.True(view.PaneViews[2].IsIssueflowCovered);
        view.IsUnderWindowPopup = false;
        Assert.False(view.PaneViews[2].IsIssueflowCovered);

        // A window of its own.
        var detached = Detach(window, 1);
        detached.SetLayout(TerminalLayout.SplitHId);
        detached.Width = 2400;
        detached.ShowIssueflow(1);
        detached.View.WindowActive = () => true;
        Settle(window);
        Assert.False(detached.View.PaneViews[1].IsIssueflowCovered);
        Ask(detached.Panes[0]!.Tab!, "q2");
        Settle(window);
        Assert.True(Open(detached.View));
        Assert.True(detached.View.PaneViews[1].IsIssueflowCovered);
        Ask(detached.Panes[0]!.Tab!, null);
        Settle(window);
        Assert.False(detached.View.PaneViews[1].IsIssueflowCovered);
        detached.Close();
        Settle(window);
    });

    /// <summary>#783: the boost card over the Issueflow pane gets a hole in the page's native window, also zoomed, and the hole goes with the card.</summary>
    [Fact]
    public void TheIssueflowPageLeavesTheBoostCardFree() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var view = Assert.IsType<IssueflowView>(window.TerminalViewControl.PaneViews[3].FindControl<Decorator>("IssueflowHost")!.Child);
        var page = new IssueflowBrowser(_ => { });
        view.FindControl<Decorator>("Browser")!.Child = page;
        Settle(window);
        Assert.Empty(page.Holes);

        void AssertHole()
        {
            var card = NativeCutouts.In(window.BoostCard.Card, window)!.Value;
            var bounds = NativeCutouts.In(page, window)!.Value;
            Assert.True(bounds.Intersects(card), $"{bounds} {card}");
            Assert.Equal(NativeCutouts.Holes(bounds, [card], window.RenderScaling), page.Holes);
        }
        vm.Tabs[0].HasBoostOffer = true;
        Settle(window);
        AssertHole();
        vm.ZoomIn();
        Settle(window);
        AssertHole();
        vm.Tabs[0].HasBoostOffer = false;
        Settle(window);
        Assert.Empty(page.Holes);
    });

    [Fact]
    public void KeysWorkInTheDetachedWindow() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var detached = Detach(window, 0);
        detached.SetLayout(TerminalLayout.SplitHId);
        detached.SwitchPane(1, vm.Tabs[1]);
        Settle(window);
        detached.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
        Assert.Equal(0, detached.View.FocusedPaneIndex);
        detached.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(detached.View.IsPaneMaximized);
        Assert.False(window.TerminalViewControl.IsPaneMaximized);
        detached.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
        Assert.Equal(WindowState.FullScreen, detached.WindowState);
        Assert.NotEqual(WindowState.FullScreen, window.WindowState);
        detached.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
        Assert.Equal(WindowState.Normal, detached.WindowState);
        // The next pane content skips tabs shown in any window (Cirrus and Delta are in the main window).
        detached.KeyPressQwerty(PhysicalKey.PageDown, RawInputModifiers.Control | RawInputModifiers.Alt);
        Settle(window);
        Assert.True(detached.Panes[0]!.IsShell);
        detached.KeyPressQwerty(PhysicalKey.W, RawInputModifiers.Control | RawInputModifiers.Shift);
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Contains("Boreal", Names(window.TerminalPaneModels));
    });

    [Fact]
    public void TheWindowStaysWhenTheMainWindowHides() => Run(TerminalLayout.Grid2x2Id, (window, _) =>
    {
        var detached = Detach(window, 1);
        window.Hide();
        Settle(window);
        Assert.True(detached.IsVisible);
        window.Show();
    });

    /// <summary>
    /// #772: the point in <paramref name="from"/>'s client area that lies over the middle of <paramref name="control"/> in another window.
    /// The headless platform puts every window's client area at the same screen origin, so a control of another window is reachable from
    /// <paramref name="from"/> only where it lies outside <paramref name="from"/>'s client area: the tests make that window wide enough.
    /// </summary>
    private static Point Over(Window from, Visual control)
    {
        var root = TopLevel.GetTopLevel(control)!;
        var point = from.PointToClient(root.PointToScreen(Center(control, root)));
        Assert.False(new Rect(from.ClientSize).Contains(point));
        return point;
    }

    private static PaneDropSpot SpotOver(MainWindow window, Window from, Visual control) =>
        Assert.IsType<PaneDropSpot>(window.PaneDropSpotAt(from.PointToScreen(Over(from, control)), from));

    private static void Drag(Window from, Visual grip, Point to)
    {
        from.MouseDown(Center(grip, from), MouseButton.Left);
        from.MouseMove(to);
        from.MouseUp(to, MouseButton.Left);
    }

    /// <summary>#772: real pointer events from the main window to a pane of a detached window: an empty pane takes it, a shown one swaps.</summary>
    [Fact]
    public void DroppingAPaneOnAnotherWindowsPaneMovesItThereOrSwapsWithoutARestart() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var view = window.TerminalViewControl;
        var detached = Detach(window, 0);
        detached.SetLayout(TerminalLayout.Grid2x2Id);
        detached.Width = 3400;
        detached.Height = 1000;
        Settle(window);
        var boreal = window.TerminalPaneModels[1]!;
        var target = detached.View.PaneViews[1];

        window.MouseDown(Center(view.PaneViews[1].GripControl, window), MouseButton.Left);
        window.MouseMove(Over(window, target));
        Assert.Equal("Flytta Boreal hit", target.DropTargetText);
        Assert.True(view.PaneViews[1].IsDragSource);
        Assert.False(view.PaneViews[1].IsDropTargetShown); // not "opens in its own window"
        window.MouseMove(Over(window, detached.View.PaneViews[3]));
        Assert.False(target.IsDropTargetShown);
        Assert.True(detached.View.PaneViews[3].IsDropTargetShown);
        window.MouseMove(Over(window, target));
        window.MouseUp(Over(window, target), MouseButton.Left);
        Settle(window);

        Assert.Same(detached, Assert.Single(window.DetachedWindows));
        Assert.Equal(["Atlas", "Boreal", null, null], Names(detached.Panes));
        Assert.Same(boreal, detached.Panes[1]);
        Assert.True(boreal.HasMirror);
        Assert.Equal([null, null, "Cirrus", "Delta"], Names(window.TerminalPaneModels));
        Assert.Equal("", ConfigStore.Load().TerminalPaneTabs[1]);
        Assert.DoesNotContain(detached.View.PaneViews, p => p.IsDropTargetShown);
        Assert.DoesNotContain(view.PaneViews, p => p.IsDragSource || p.IsDropTargetShown);

        // On a pane that shows something the two swap places between the windows.
        var cirrus = window.TerminalPaneModels[2]!;
        window.MouseDown(Center(view.PaneViews[2].GripControl, window), MouseButton.Left);
        window.MouseMove(Over(window, target));
        Assert.Equal("Byt plats med Cirrus", target.DropTargetText);
        window.MouseUp(Over(window, target), MouseButton.Left);
        Settle(window);
        Assert.Same(cirrus, detached.Panes[1]);
        Assert.Same(boreal, window.TerminalPaneModels[2]);
        Assert.True(boreal.HasMirror && cirrus.HasMirror);
        Assert.Equal("Cirrus, Atlas – BoosterAI", detached.Title);
        Assert.Equal("t-Boreal", ConfigStore.Load().TerminalPaneTabs[2]);
    });

    /// <summary>#772: a 1-pane window has the handle while another window is open; dropping its pane closes it. Escape cancels.</summary>
    [Fact]
    public void ADetachedWindowsOnlyPaneGoesBackByDragAndTheWindowCloses() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var view = window.TerminalViewControl;
        var detached = Detach(window, 1);
        var boreal = detached.Panes[0]!;
        var grip = detached.View.PaneViews[0].GripControl;
        Assert.True(grip.IsVisible);
        Assert.False(detached.View.PaneViews[0].MoveMenuItem.IsVisible);
        Assert.False(detached.View.PaneViews[0].TitleColorControl.IsVisible); // the handle carries the colour (#649)

        detached.MouseDown(Center(grip, detached), MouseButton.Left);
        detached.MouseMove(Over(detached, view.PaneViews[1]));
        Assert.Equal("Flytta Boreal hit", view.PaneViews[1].DropTargetText);
        detached.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.Null(detached.View.DraggedPaneIndex);
        Assert.False(view.PaneViews[1].IsDropTargetShown);
        detached.MouseUp(Over(detached, view.PaneViews[1]), MouseButton.Left);
        Settle(window);
        Assert.Same(boreal, detached.Panes[0]);

        Drag(detached, grip, Over(detached, view.PaneViews[1]));
        Settle(window);
        Assert.False(detached.IsVisible);
        Assert.Empty(window.DetachedWindows);
        Assert.Same(boreal, window.TerminalPaneModels[1]);
        Assert.True(boreal.HasMirror);
        Assert.Equal(["Atlas", "Boreal", "Cirrus", "Delta"], Names(window.TerminalPaneModels));
        Assert.Equal("t-Boreal", ConfigStore.Load().TerminalPaneTabs[1]);
    });

    [Fact]
    public void TheMainWindowsOnlyPaneSwapsOrMovesToAnotherWindowAndItsViewCloses() => Run(TerminalLayout.SingleId, (window, vm) =>
    {
        var view = window.TerminalViewControl;
        Assert.False(view.PaneViews[0].GripControl.IsVisible); // no other window yet
        var detached = Detach(window, 0);
        window.OpenTerminalView(vm.Tabs[1]);
        detached.Width = 3400;
        Settle(window);
        Assert.True(view.PaneViews[0].GripControl.IsVisible);
        var boreal = window.TerminalPaneModels[0]!;
        var atlas = detached.Panes[0]!;

        window.MouseDown(Center(view.PaneViews[0].GripControl, window), MouseButton.Left);
        window.MouseMove(Over(window, detached.View.PaneViews[0]));
        Assert.Equal("Byt plats med Boreal", detached.View.PaneViews[0].DropTargetText);
        window.MouseUp(Over(window, detached.View.PaneViews[0]), MouseButton.Left);
        Settle(window);
        Assert.Same(atlas, window.TerminalPaneModels[0]);
        Assert.Same(boreal, detached.Panes[0]);
        Assert.Equal(vm.Tabs[0], window.TerminalViewTab);

        detached.SetLayout(TerminalLayout.SplitHId);
        Settle(window);
        Drag(window, view.PaneViews[0].GripControl, Over(window, detached.View.PaneViews[1]));
        Settle(window);
        Assert.False(view.IsVisible);
        Assert.Null(window.TerminalViewTab);
        Assert.Equal(["Boreal", "Atlas"], Names(detached.Panes));
        Assert.True(atlas.HasMirror);

        // With the last other window gone, a 1-pane view has no handle again.
        detached.Close();
        Settle(window);
        window.OpenTerminalView(vm.Tabs[2]);
        Settle(window);
        Assert.False(view.PaneViews[0].GripControl.IsVisible);
        Assert.True(view.PaneViews[0].TitleColorControl.IsVisible);
    });

    [Fact]
    public void APaneMovesBetweenTwoDetachedWindows() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        var first = Detach(window, 0);
        var second = Detach(window, 1);
        second.SetLayout(TerminalLayout.SplitHId);
        second.Width = 2400;
        Settle(window);
        var atlas = first.Panes[0]!;
        var spot = SpotOver(window, first, second.View.PaneViews[1]);
        Assert.Same(second.View, spot.View);
        Assert.Equal(1, spot.Pane);

        Assert.True(first.View.BeginPaneDrag(0));
        Assert.True(first.View.HoverOutside(spot));
        Assert.Equal("Flytta Atlas hit", second.View.PaneViews[1].DropTargetText);
        Assert.True(first.View.DropOutside(default, spot));
        Settle(window);
        Assert.False(first.IsVisible);
        Assert.Same(second, Assert.Single(window.DetachedWindows));
        Assert.Equal(["Boreal", "Atlas"], Names(second.Panes));
        Assert.Same(atlas, second.Panes[1]);
        Assert.DoesNotContain(second.View.PaneViews, p => p.IsDropTargetShown);
    });

    /// <summary>
    /// #773: the Issueflow pane swaps with another pane of the main window by its handle; its saved slot goes along to the next opening. The
    /// page hides while the drag draws over its pane (the dragged pane, or the one it would drop on), and the model stays the same.
    /// </summary>
    [Fact]
    public void TheIssueflowPaneSwapsWithinTheMainWindowAndItsSlotIsSaved() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var view = window.TerminalViewControl;
        var issueflow = window.TerminalPaneModels[3]!;
        Assert.True(issueflow.IsIssueflow);
        Assert.Equal(TerminalLayout.IssueflowSlotId, ConfigStore.Load().TerminalPaneTabs[3]);
        Assert.True(view.PaneViews[3].GripControl.IsVisible);
        Assert.False(view.PaneViews[3].IsIssueflowCovered);

        // Another pane dragged over Issueflow: the page hides, so the frame shows; Esc brings it back.
        window.MouseDown(Center(view.PaneViews[1].GripControl, window), MouseButton.Left);
        window.MouseMove(Center(view.PaneViews[3], window));
        Assert.Equal("Byt plats med Boreal", view.PaneViews[3].DropTargetText);
        Assert.True(view.PaneViews[3].IsIssueflowCovered);
        window.MouseMove(Center(view.PaneViews[2], window));
        Assert.False(view.PaneViews[3].IsIssueflowCovered);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(Center(view.PaneViews[2], window), MouseButton.Left);
        Settle(window);
        Assert.Same(issueflow, window.TerminalPaneModels[3]);

        // Issueflow dragged onto pane 0: hidden while it is the dragged pane, shown again in its new place.
        window.MouseDown(Center(view.PaneViews[3].GripControl, window), MouseButton.Left);
        Assert.True(view.PaneViews[3].IsIssueflowCovered);
        window.MouseMove(Center(view.PaneViews[0], window));
        Assert.Equal("Byt plats med Issueflow.", view.PaneViews[0].DropTargetText);
        window.MouseUp(Center(view.PaneViews[0], window), MouseButton.Left);
        Settle(window);
        Assert.Same(issueflow, window.TerminalPaneModels[0]);
        Assert.Equal(["Issueflow.", "Boreal", "Cirrus", "Atlas"], Names(window.TerminalPaneModels));
        Assert.IsType<IssueflowView>(view.PaneViews[0].FindControl<Decorator>("IssueflowHost")!.Child);
        Assert.Null(view.PaneViews[3].FindControl<Decorator>("IssueflowHost")!.Child);
        Assert.DoesNotContain(view.PaneViews, p => p.IsIssueflowCovered || p.IsDropTargetShown);
        var saved = ConfigStore.Load().TerminalPaneTabs;
        Assert.Equal(TerminalLayout.IssueflowSlotId, saved[0]);
        Assert.Equal("t-Atlas", saved[3]);

        // The next opening (as after a restart) shows Issueflow in its new place.
        window.CloseTerminalView();
        window.OpenTerminalView(vm.Tabs[0]);
        Settle(window);
        Assert.Equal(["Issueflow.", "Boreal", "Cirrus", "Atlas"], Names(window.TerminalPaneModels));

        // Picking Issueflow in another pane swaps the two: never a second Issueflow pane.
        window.ShowPaneIssueflow(2);
        Settle(window);
        Assert.Equal(["Cirrus", "Boreal", "Issueflow.", "Atlas"], Names(window.TerminalPaneModels));
        Assert.Single(window.TerminalPaneModels, m => m?.IsIssueflow == true);
    });

    /// <summary>
    /// #773: Issueflow and Statistics move to a pane of another window as agents do (#772): an empty pane takes them and a shown one swaps.
    /// The model goes as it is, so the page moves along without loading again (#759), and Issueflow stays in one pane over all windows.
    /// </summary>
    [Fact]
    public void IssueflowAndStatisticsMoveToAndSwapWithAPaneOfAnotherWindow() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.ShowPaneStatistics(2, sample: true);
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        var detached = Detach(window, 0);
        detached.SetLayout(TerminalLayout.SplitHId);
        detached.Width = 2400;
        Settle(window);
        var view = window.TerminalViewControl;
        var issueflow = window.TerminalPaneModels[3]!;
        var statistics = window.TerminalPaneModels[2]!;
        Assert.True(detached.View.IssueflowEnabled);

        // Issueflow onto the detached window's empty pane: it moves, and its main window pane becomes empty.
        var spot = SpotOver(window, window, detached.View.PaneViews[1]);
        Assert.Equal(1, spot.Pane);
        Assert.True(view.BeginPaneDrag(3));
        Assert.True(view.HoverOutside(spot));
        Assert.Equal("Flytta Issueflow. hit", detached.View.PaneViews[1].DropTargetText);
        Assert.True(view.PaneViews[3].IsIssueflowCovered);
        Assert.True(view.DropOutside(default, spot));
        Settle(window);
        Assert.Same(issueflow, detached.Panes[1]);
        Assert.Null(window.TerminalPaneModels[3]);
        Assert.Equal("", ConfigStore.Load().TerminalPaneTabs.ElementAtOrDefault(3) ?? ""); // trailing empty slots are not saved
        Assert.IsType<IssueflowView>(detached.View.PaneViews[1].FindControl<Decorator>("IssueflowHost")!.Child);
        Assert.False(detached.View.PaneViews[1].IsIssueflowCovered);
        Assert.Equal("Issueflow., Atlas – BoosterAI", detached.Title); // the pane it went to has the focus
        Assert.True(Assert.IsType<PaneTabChoice>(detached.View.PaneViews[1].FindControl<ComboBox>("TabSwitch")!.SelectedItem).IsIssueflow);

        // A pane of the main window dragged over it: its page hides for the frame there too.
        Assert.True(view.BeginPaneDrag(1));
        Assert.True(view.HoverOutside(SpotOver(window, window, detached.View.PaneViews[1])));
        Assert.Equal("Byt plats med Boreal", detached.View.PaneViews[1].DropTargetText);
        Assert.True(detached.View.PaneViews[1].IsIssueflowCovered);
        view.EndPaneDrag();
        Assert.False(detached.View.PaneViews[1].IsIssueflowCovered);

        // Statistics onto Atlas there: the two swap.
        Assert.True(window.MovePaneAcross(view, 2, new PaneDropSpot(detached.View, 0)));
        Settle(window);
        Assert.Same(statistics, detached.Panes[0]);
        Assert.Equal("Atlas", window.TerminalPaneModels[2]!.Title);

        // Issueflow back onto Boreal in the main window: they swap, and the slot is saved.
        Assert.True(window.MovePaneAcross(detached.View, 1, new PaneDropSpot(view, 1)));
        Settle(window);
        Assert.Same(issueflow, window.TerminalPaneModels[1]);
        Assert.Equal("Boreal", detached.Panes[1]!.Title);
        Assert.Equal(TerminalLayout.IssueflowSlotId, ConfigStore.Load().TerminalPaneTabs[1]);

        // Picking Issueflow in the detached window takes it from the main window, whose pane becomes empty.
        detached.ShowIssueflow(1);
        Settle(window);
        Assert.Same(issueflow, detached.Panes[1]);
        Assert.Null(window.TerminalPaneModels[1]);
        // And picking it in the main window takes it back.
        window.ShowPaneIssueflow(3);
        Settle(window);
        Assert.Same(issueflow, window.TerminalPaneModels[3]);
        Assert.Equal(["Statistik", null], Names(detached.Panes));
        Assert.Single(window.TerminalPaneModels.Concat(detached.Panes), m => m?.IsIssueflow == true);
    });

    /// <summary>
    /// #773: the main window's 1-pane view never shows Issueflow or Statistics: a drop that would put one there does nothing, either way.
    /// </summary>
    [Fact]
    public void TheMainWindowsOnePaneViewTakesNoIssueflowOrStatistics() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var issueflow = window.TerminalPaneModels[3]!;
        var detached = Detach(window, 3);
        Assert.Same(issueflow, Assert.Single(detached.Panes));
        window.CloseTerminalView();
        window.SetTerminalLayout(TerminalLayout.SingleId);
        window.OpenTerminalView(vm.Tabs[1]);
        detached.Width = 420;
        detached.Height = 280;
        Settle(window);
        var view = window.TerminalViewControl;
        var boreal = window.TerminalPaneModels[0]!;

        // As the drag asks: with the dragged pane's model.
        var onto = window.PaneDropSpotAt(detached.PointToScreen(Over(detached, view.PaneViews[0])), detached, issueflow)!.Value;
        Assert.Equal(0, SpotOver(window, detached, view.PaneViews[0]).Pane); // an agent would go there
        Assert.Same(view, onto.View);
        Assert.Equal(-1, onto.Pane);
        Assert.True(detached.View.BeginPaneDrag(0));
        Assert.False(detached.View.HoverOutside(onto));
        Assert.False(view.PaneViews[0].IsDropTargetShown);
        detached.View.EndPaneDrag();
        Assert.False(window.MovePaneAcross(detached.View, 0, new PaneDropSpot(view, 0)));

        // Nor does the 1-pane view's agent swap with it.
        detached.Width = 3400;
        detached.Height = 960;
        Settle(window);
        Assert.Equal(-1, window.PaneDropSpotAt(window.PointToScreen(Over(window, detached.View.PaneViews[0])), window, boreal)!.Value.Pane);
        Assert.False(window.MovePaneAcross(view, 0, new PaneDropSpot(detached.View, 0)));
        Assert.Same(boreal, window.TerminalPaneModels[0]);
        Assert.Same(issueflow, detached.Panes[0]);
    });

    [Fact]
    public void WebpageMovesBetweenWindowsWithoutDuplicatingThePane() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.ShowPaneWebpage(3);
        Settle(window);
        var page = window.TerminalPaneModels[3]!;
        var detached = Detach(window, 3);
        Assert.True(detached.ShowsWebpage);
        Assert.Same(page, Assert.Single(detached.Panes));
        window.ShowPaneWebpage(2);
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Same(page, window.TerminalPaneModels[2]);
        Assert.Single(window.TerminalPaneModels, model => model?.IsWebpage == true);
    });

    /// <summary>
    /// #773: ⋮ Öppna i eget fönster opens Issueflow in a window of its own; closing that window brings it back to an empty pane of the main
    /// window, else it ends there (its page waits parked, #759). Turning Issueflow off empties its pane there too.
    /// </summary>
    [Fact]
    public void IssueflowOpensInItsOwnWindowAndComesBackWhenItCloses() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
    {
        window.ShowPaneStatistics(2, sample: true);
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        var issueflow = window.TerminalPaneModels[3]!;
        Assert.True(window.TerminalViewControl.PaneViews[2].DetachMenuItem.IsVisible);
        var detached = Detach(window, 3);
        Assert.Same(issueflow, Assert.Single(detached.Panes));
        Assert.Equal("Issueflow. – BoosterAI", detached.Title);
        Assert.Null(window.TerminalPaneModels[3]);
        Assert.IsType<IssueflowView>(detached.View.PaneViews[0].FindControl<Decorator>("IssueflowHost")!.Child);
        // While it is there, the main window makes no second Issueflow pane from the saved slot or by stepping.
        Assert.Equal("", ConfigStore.Load().TerminalPaneTabs.ElementAtOrDefault(3) ?? ""); // trailing empty slots are not saved

        detached.Close();
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        Assert.Same(issueflow, window.TerminalPaneModels[3]);
        Assert.Equal(TerminalLayout.IssueflowSlotId, ConfigStore.Load().TerminalPaneTabs[3]);

        // Statistics by dragging it out; with the main window's view closed, a closing window's Issueflow has no pane to go to.
        var statistics = window.TerminalPaneModels[2]!;
        var outside = new Point(window.ClientSize.Width + 150, 300);
        Drag(window, window.TerminalViewControl.PaneViews[2].GripControl, outside);
        Settle(window);
        var own = Assert.Single(window.DetachedWindows);
        Assert.Same(statistics, Assert.Single(own.Panes));
        own.SetLayout(TerminalLayout.SplitHId);
        own.ShowIssueflow(1);
        Settle(window);
        Assert.Same(issueflow, own.Panes[1]);
        Assert.Null(window.TerminalPaneModels[3]);

        window.SetIssueflowEnabled(false);
        Settle(window);
        Assert.False(own.View.IssueflowEnabled);
        Assert.Equal(["Statistik", null], Names(own.Panes));
        window.SetIssueflowEnabled(true);
        own.ShowIssueflow(1);
        window.CloseTerminalView();
        own.Close();
        Settle(window);
        Assert.Empty(window.DetachedWindows);
        window.OpenTerminalView(vm.Tabs[0]);
        Settle(window);
        Assert.DoesNotContain(window.TerminalPaneModels, m => m?.IsIssueflow == true);
    });
}
