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
        outside = new Point(detached.ClientSize.Width + 100, 200);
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
    public void TheWindowStaysWhenTheMainWindowHidesAndStatisticsAndIssueflowCannotBeDetached() => Run(TerminalLayout.Grid2x2Id, (window, _) =>
    {
        window.ShowPaneStatistics(2, sample: true);
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        Settle(window);
        Assert.False(window.TerminalViewControl.PaneViews[2].DetachMenuItem.IsVisible);
        Assert.False(window.TerminalViewControl.PaneViews[3].DetachMenuItem.IsVisible);
        Assert.Null(window.DetachPane(2));
        var detached = Detach(window, 1);
        window.Hide();
        Settle(window);
        Assert.True(detached.IsVisible);
        window.Show();
    });
}
