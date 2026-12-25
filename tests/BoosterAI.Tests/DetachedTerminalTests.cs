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
    public void APaneMovesBetweenTwoDetachedWindowsAndIssueflowAndStatisticsStay() => Run(TerminalLayout.Grid2x2Id, (window, vm) =>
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

        // The main window's Statistics and Issueflow panes keep their place: no frame, and a drop does nothing.
        window.ShowPaneStatistics(2, sample: true);
        window.SetIssueflowEnabled(true);
        window.ShowPaneIssueflow(3);
        second.Width = 800;
        second.Height = 400;
        Settle(window);
        var view = window.TerminalViewControl;
        foreach (var locked in new[] { 2, 3 })
        {
            var over = SpotOver(window, second, view.PaneViews[locked]);
            Assert.Same(view, over.View);
            Assert.Equal(-1, over.Pane);
            Assert.True(second.View.BeginPaneDrag(1));
            Assert.False(second.View.HoverOutside(over));
            Assert.DoesNotContain(view.PaneViews, p => p.IsDropTargetShown);
            Assert.DoesNotContain(second.View.PaneViews, p => p.IsDropTargetShown); // not "opens in its own window" either
            Assert.False(second.View.DropOutside(default, over));
            second.View.EndPaneDrag();
            Assert.False(window.MovePaneAcross(second.View, 1, new PaneDropSpot(view, locked)));
        }
        Assert.False(window.MovePaneAcross(view, 2, new PaneDropSpot(second.View, 0))); // nor do they leave
        Assert.True(window.TerminalPaneModels[2]!.IsStatistics);
        Assert.True(window.TerminalPaneModels[3]!.IsIssueflow);
        Assert.Equal(["Boreal", "Atlas"], Names(second.Panes));
    });
}
