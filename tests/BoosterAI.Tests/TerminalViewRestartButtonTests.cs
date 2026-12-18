using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The ↻ restart button in the embedded terminal view (#411): visible in both 1-pane and multi-pane headers whenever
/// <see cref="TabViewModel.ShowReload"/> is true (unapplied agent/model change, waiting restart, exited CLI or reloadable orchestra),
/// hidden on unchanged running tabs and empty panes, and routed through <see cref="MainWindow.RestartTabAsync"/>.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewRestartButtonTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-restart").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewRestartButtonTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Session(string layout = TerminalLayout.SingleId, string handoff = Handoff.Never)
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = layout,
            ContextHandoff = handoff,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Model = "standard", Enabled = true },
            ],
        });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void RestartButtonIsHiddenOnUnchangedRunningTabsInSingleAndMultiPane()
    {
        var (singleVisible, pane0Visible, pane1Visible, emptyVisible) = UiSession.Run(() =>
        {
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var singleBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                var single = singleBtn.IsVisible;

                window.SetTerminalLayout("three");
                Dispatcher.UIThread.RunJobs();
                var panes = window.TerminalViewControl.PaneViews;
                return (single,
                    panes[0].FindControl<Button>("RestartButton")!.IsVisible,
                    panes[1].FindControl<Button>("RestartButton")!.IsVisible,
                    panes[2].FindControl<Button>("RestartButton")!.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.False(singleVisible);
        Assert.False(pane0Visible);
        Assert.False(pane1Visible);
        Assert.False(emptyVisible);
    }

    [Fact]
    public void RestartButtonShowsWithChangedClassAndTipInSingleAndMultiPane()
    {
        var (singleVis, singleChanged, singleWaiting, singleTip, singleName, expectedTip, expectedName, pane0Vis, pane0Changed, pane1Vis) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                var tab = vm.Tabs[0];
                tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "codex");
                window.OpenTerminalView(tab);
                Dispatcher.UIThread.RunJobs();
                var btn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                var sVis = btn.IsVisible;
                var sChg = btn.Classes.Contains("changed");
                var sWait = btn.Classes.Contains("waiting");
                var sTip = ToolTip.GetTip(btn) as string;
                var sName = AutomationProperties.GetName(btn);

                window.SetTerminalLayout("split-h");
                Dispatcher.UIThread.RunJobs();
                var p0Btn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                var p1Btn = window.TerminalViewControl.PaneViews[1].FindControl<Button>("RestartButton")!;
                return (sVis, sChg, sWait, sTip, sName, tab.RestartTip, tab.ReloadName,
                    p0Btn.IsVisible, p0Btn.Classes.Contains("changed"), p1Btn.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.True(singleVis);
        Assert.True(singleChanged);
        Assert.False(singleWaiting);
        Assert.Equal(expectedTip, singleTip);
        Assert.Equal(expectedName, singleName);
        Assert.True(pane0Vis);
        Assert.True(pane0Changed);
        Assert.False(pane1Vis);
    }

    [Fact]
    public void RestartButtonClickInSinglePaneRunsRestartPathAndStaysInTerminalView()
    {
        var (shown, errorKind, stillOpen) = UiSession.Run(() =>
        {
            var vm = Session();
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                var tab = vm.Tabs[0];
                tab.Model = tab.Models.First(m => m != "claude-opus-5-5");
                window.OpenTerminalView(tab);
                Dispatcher.UIThread.RunJobs();
                var btn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                Assert.True(btn.IsVisible);
                Click(btn);
                return (window.TerminalViewTab, vm.Error.Kind, window.TerminalViewControl.IsEffectivelyVisible);
            }
            finally { window.Close(); }
        });
        Assert.Equal("Atlas", shown!.Name);
        Assert.Equal(ErrorKind.RestartUnavailable, errorKind);
        Assert.True(stillOpen);
    }

    [Fact]
    public void RestartButtonClickInMultiPaneRestartsTheClickedPaneTab()
    {
        var (requestedTab, errorKind, stillMulti) = UiSession.Run(() =>
        {
            var vm = Session(layout: "split-h");
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                var changedTab = vm.Tabs[1];
                changedTab.SelectedAgentChoice = changedTab.AgentChoices.First(c => c.Llm == "claude");
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                TabViewModel? requested = null;
                window.TerminalViewControl.RestartRequested += t => requested = t;
                var pane1Btn = window.TerminalViewControl.PaneViews[1].FindControl<Button>("RestartButton")!;
                Assert.True(pane1Btn.IsVisible);
                Assert.False(window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!.IsVisible);
                Click(pane1Btn);
                return (requested?.Name, vm.Error.Kind, window.EffectiveTerminalLayout.IsMulti);
            }
            finally { window.Close(); }
        });
        Assert.Equal("Boreal", requestedTab);
        Assert.Equal(ErrorKind.RestartUnavailable, errorKind);
        Assert.True(stillMulti);
    }

    [Fact]
    public void RestartButtonClickCancelsPendingRestartInSingleAndMultiPane()
    {
        var (singleWaitingBefore, singlePendingAfter, multiWaitingBefore, multiPendingAfter) = UiSession.Run(() =>
        {
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                var tab0 = vm.Tabs[0];
                tab0.Model = tab0.Models.First(m => m != "claude-opus-5-5");
                tab0.PendingRestart = true;
                window.OpenTerminalView(tab0);
                Dispatcher.UIThread.RunJobs();
                var singleBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                var sWait = singleBtn.Classes.Contains("waiting");
                Click(singleBtn);
                var sAfter = tab0.PendingRestart;

                var tab1 = vm.Tabs[1];
                tab1.SelectedAgentChoice = tab1.AgentChoices.First(c => c.Llm == "claude");
                tab1.PendingRestart = true;
                window.SetTerminalLayout("split-h");
                Dispatcher.UIThread.RunJobs();
                var pane1Btn = window.TerminalViewControl.PaneViews[1].FindControl<Button>("RestartButton")!;
                var mWait = pane1Btn.Classes.Contains("waiting");
                Click(pane1Btn);
                return (sWait, sAfter, mWait, tab1.PendingRestart);
            }
            finally { window.Close(); }
        });
        Assert.True(singleWaitingBefore);
        Assert.False(singlePendingAfter);
        Assert.True(multiWaitingBefore);
        Assert.False(multiPendingAfter);
    }

    [Fact]
    public void RestartButtonShowsWhenCliExitedInSingleAndMultiPane()
    {
        var (singleVis, singleChanged, pane0Vis) = UiSession.Run(() =>
        {
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                var tab = vm.Tabs[0];
                tab.SetState(TabState.CliExited, 1);
                window.OpenTerminalView(tab);
                Dispatcher.UIThread.RunJobs();
                var singleBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                var sVis = singleBtn.IsVisible;
                var sChg = singleBtn.Classes.Contains("changed");

                window.SetTerminalLayout("split-h");
                Dispatcher.UIThread.RunJobs();
                var p0Btn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
                return (sVis, sChg, p0Btn.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.True(singleVis);
        Assert.False(singleChanged);
        Assert.True(pane0Vis);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFirstClickInTheRestartDialogAnswersOnceAfterTabUpdates(bool fromModelMenu)
    {
        UiSession.Run(() =>
        {
            var vm = Session();
            var tab = vm.Tabs[0];
            tab.SetState(TabState.Running, null, activity: Activity.Busy);
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(tab, t => new TerminalViewModel(t, () => null));
                Dispatcher.UIThread.RunJobs();
                var pane = window.TerminalViewControl.PaneViews[0];
                var model = tab.Models.First(m => m != tab.Model);
                if (fromModelMenu)
                {
                    PointerClick(pane.FindControl<Button>("AgentButton")!);
                    var picker = window.OwnedWindows.OfType<AgentModelPickerWindow>().Single();
                    picker.Model.Model = model;
                    Dispatcher.UIThread.RunJobs();
                    PointerClick(picker.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Loc.Get("agentPicker.apply"))));
                }
                else
                {
                    tab.Model = model;
                    Dispatcher.UIThread.RunJobs();
                    PointerClick(pane.FindControl<Button>("RestartButton")!);
                }
                var dialog = Assert.Single(window.OwnedWindows.OfType<ConfirmRestartWindow>().Concat(window.OwnedWindows.OfType<AgentModelPickerWindow>().SelectMany(p => p.OwnedWindows.OfType<ConfirmRestartWindow>())));
                try
                {
                    Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => b.IsVisible && (b.Content as string)?.Contains("idle", StringComparison.OrdinalIgnoreCase) == true);
                    var wait = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Loc.Get("restartConfirm.now")));
                    var focused = Assert.IsAssignableFrom<Control>(dialog.FocusManager?.GetFocusedElement());
                    Assert.Same(dialog, TopLevel.GetTopLevel(focused));
                    var clicks = 0;
                    wait.Click += (_, _) => clicks++;
                    PointerClick(wait, () =>
                    {
                        Assert.True(wait.IsPressed);
                        tab.SetCpuLevel(CpuLevel.High, 2.8);
                        tab.SetState(TabState.Running, null, activity: Activity.Working);
                    });
                    Assert.False(dialog.IsVisible);
                    Assert.Equal(1, clicks);
                    var returned = Assert.IsAssignableFrom<Visual>(window.FocusManager?.GetFocusedElement());
                    Assert.True(ReferenceEquals(returned, pane) || pane.IsVisualAncestorOf(returned));
                }
                finally { if (dialog.IsVisible) dialog.Close(RestartChoice.Cancel); }
            }
            finally { window.Close(); }
        });
    }

    private static void PointerClick(Control control, Action? afterPress = null)
    {
        var root = TopLevel.GetTopLevel(control)!;
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;
        root.MouseMove(point);
        root.MouseDown(point, MouseButton.Left);
        afterPress?.Invoke();
        Dispatcher.UIThread.RunJobs();
        root.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

}
