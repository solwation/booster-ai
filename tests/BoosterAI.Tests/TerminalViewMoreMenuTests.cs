using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using CheckBox = Avalonia.Controls.CheckBox;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The ⋮ More actions menu (#433) in the terminal view's headers: Rensa and Sammanfatta moved from the segmented control (#398) into a
/// menu behind a ⋮ button at the far right of the 1-pane header and of every pane header, with a Loc name and tooltip, reachable with the
/// keyboard, the same enable rules (#422) and the same wait-until-idle question, which opens below the ⋮ button. Its Stäng av unticks the
/// tab exactly as the row's checkbox on the main page does.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewMoreMenuTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-more").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewMoreMenuTests()
    {
        ConfigStore.UseFile(System.IO.Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Session(string layout = TerminalLayout.SingleId, Activity activity = Activity.Idle, string secondLlm = "codex")
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = layout,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = secondLlm, Model = "standard", Enabled = true },
            ],
        });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: activity);
            tab.RefreshInputState(new TabLog(42, 1, true, null, false, Activity: activity) { CliStartAt = 5, MirrorProtocol = TabMirror.Protocol }, DateTime.UtcNow);
        }
        return vm;
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.TerminalViewControl.Tick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rect At(Control c, Visual root) => new(c.TranslatePoint(default, root)!.Value, c.Bounds.Size);

    private static void Click(Control control, Action? afterPress = null)
    {
        var root = TopLevel.GetTopLevel(control)!;
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;
        root.MouseMove(point);
        root.MouseDown(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        afterPress?.Invoke();
        root.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void HeadersHaveOneMoreButtonAtTheFarRightWithNameTooltipAndBothItemsInOrder()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                var view = window.TerminalViewControl;
                var more = view.PaneViews[0].FindControl<Button>("MoreButton")!;
                var single = (more.IsEffectivelyVisible, AutomationProperties.GetName(more), ToolTip.GetTip(more) as string,
                    (more.Flyout as MenuFlyout)?.Items.OfType<MenuItem>().Select(i => i.Name).ToArray(),
                    // Far right of the 1-pane pane header (#438): nothing of the header's own row lies to its right, and the header sits
                    // below the view's title row (Layout, ?), not in it.
                    more.GetVisualAncestors().OfType<Grid>().First().Children.Where(c => c.IsVisible && !ReferenceEquals(c, more))
                        .All(c => At(c, window).Right <= At(more, window).Left + 0.5)
                        && At(more, window).Top >= At(view.FindControl<Button>("LayoutButton")!, window).Bottom,
                    view.GetVisualDescendants().OfType<Control>().Any(c => c.Name is "ContextButtons" or "ClearButton" or "CompactButton"));

                window.SetTerminalLayout(TerminalLayout.ThreeId);
                Settle(window);
                var panes = view.PaneViews;
                var paneRows = panes.Select(p =>
                {
                    var b = p.FindControl<Button>("MoreButton")!;
                    var header = b.GetVisualAncestors().OfType<Grid>().First();
                    var rightmost = header.Children.Where(c => c.IsVisible && !ReferenceEquals(c, b)).All(c => At(c, window).Right <= At(b, window).Left + 0.5);
                    var inside = At(b, window).Right <= At(p, window).Right + 0.5;
                    return (b.IsEffectivelyVisible, AutomationProperties.GetName(b), rightmost, inside);
                }).ToArray();
                return (single, paneRows);
            }
            finally { window.Close(); }
        });
        Assert.True(r.single.Item1);
        Assert.Equal("Fler åtgärder", r.single.Item2);
        Assert.Equal("Fler åtgärder", r.single.Item3);
        Assert.Equal(new[] { "ClearItem", "CompactItem", "BoostItem", "MaximizeItem", "MoveItem", "DetachItem", "TurnOffItem" }, r.single.Item4);
        Assert.True(r.single.Item5);
        Assert.False(r.single.Item6);
        // Two running tabs in a 3-pane layout: two panes with the ⋮ button at their far right, the empty third pane without one.
        Assert.Equal((true, "Fler åtgärder", true, true), r.paneRows[0]);
        Assert.Equal((true, "Fler åtgärder", true, true), r.paneRows[1]);
        Assert.False(r.paneRows[2].Item1);
    }

    [Fact]
    public void EnglishNameAndTooltipComeFromLoc()
    {
        var (name, tip) = UiSession.Run(() =>
        {
            Loc.Use("en");
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                var more = window.TerminalViewControl.PaneViews[0].FindControl<Button>("MoreButton")!;
                return (AutomationProperties.GetName(more), ToolTip.GetTip(more) as string);
            }
            finally { window.Close(); Loc.Use("sv"); }
        });
        Assert.Equal("More actions", name);
        Assert.Equal("More actions", tip);
    }

    [Fact]
    public void KeyboardOpensTheMenuWithAltDownAndEnterAndEscClosesIt()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                var more = window.TerminalViewControl.PaneViews[0].FindControl<Button>("MoreButton")!;
                var focusable = more.Focusable && more.IsTabStop;
                more.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
                Dispatcher.UIThread.RunJobs();
                var altDown = more.Flyout is { IsOpen: true };
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                var escClosed = more.Flyout is { IsOpen: false };
                more.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                var enter = more.Flyout is { IsOpen: true };
                more.Flyout?.Hide();
                Dispatcher.UIThread.RunJobs();
                return (focusable, altDown, escClosed, enter);
            }
            finally { window.Close(); }
        });
        Assert.True(r.focusable);
        Assert.True(r.altDown);
        Assert.True(r.escClosed);
        Assert.True(r.enter);
    }

    [Fact]
    public void MenuItemsFollowTheAgentsCommandsAndExplainWhyTheyAreOff()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            // Boreal runs aider: Rensa (/clear) but no Sammanfatta (#422).
            var vm = Session(TerminalLayout.SplitHId, secondLlm: "aider");
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                var pane = window.TerminalViewControl.PaneViews[1];
                var clear = pane.FindControl<MenuItem>("ClearItem")!;
                var compact = pane.FindControl<MenuItem>("CompactItem")!;
                return (pane.Model?.Tab?.Name, clear.IsEnabled, compact.IsEnabled, ToolTip.GetTip(compact) as string, ToolTip.GetShowOnDisabled(compact));
            }
            finally { window.Close(); }
        });
        Assert.Equal("Boreal", r.Item1);
        Assert.True(r.Item2);
        Assert.False(r.Item3);
        Assert.Equal(Loc.Format("terminal.compact.missing", Loc.Display("llm", "aider")), r.Item4);
        Assert.True(r.Item5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChoosingAnItemOnABusyTabAsksBelowTheMoreButtonAndWaitsVisibly(bool multi)
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session(multi ? TerminalLayout.SplitHId : TerminalLayout.SingleId, Activity.Busy);
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                Control header = window.TerminalViewControl.PaneViews[0];
                var more = header.FindControl<Button>("MoreButton")!;
                Click(more);
                var item = header.FindControl<MenuItem>("CompactItem")!;
                Click(item);
                var menuClosed = more.Flyout is { IsOpen: false };
                var asked = FlyoutBase.GetAttachedFlyout(more) is Flyout { IsOpen: true };
                var answer = header.FindControl<Button>("ContextPrimary")!;
                Click(answer, () => Assert.Same(answer, window.FocusManager?.GetFocusedElement()));
                Settle(window);
                return (menuClosed, asked, vm.Tabs[0].PendingContext?.Kind, more.Classes.Contains("waiting"), ToolTip.GetTip(more) as string,
                    AutomationProperties.GetHelpText(more), item.Header as string);
            }
            finally { window.Close(); }
        });
        Assert.True(r.menuClosed);
        Assert.True(r.asked);
        Assert.Equal(ContextCommand.CompactKind, r.Item3);
        Assert.True(r.Item4);
        Assert.Equal("Fler åtgärder\nSammanfattar när ledig …", r.Item5);
        Assert.Equal("Sammanfattar när ledig …", r.Item6);
        Assert.Equal("Sammanfattar när ledig …", r.Item7);
    }

    private sealed record Outcome(bool Enabled, bool Closing, bool? BoxChecked, string? Asked);

    /// <summary>The row checkbox of <paramref name="tab"/> on the main page.</summary>
    private static CheckBox Box(MainWindow window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<CheckBox>().First(b => ReferenceEquals(b.DataContext, tab) && b.GetValue(Grid.ColumnProperty) == 2);

    /// <summary>
    /// Unticks Boreal through its row's checkbox (a click as the user makes it) or the terminal view's ⋮ Stäng av; an active tab's
    /// question is answered with <paramref name="answer"/>. Returns the tab's and the checkbox's state.
    /// </summary>
    private static Outcome TurnOff(bool viaMenu, Activity activity, CloseTabChoice answer, bool multi)
    {
        return UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session(multi ? TerminalLayout.SplitHId : TerminalLayout.SingleId, activity);
            var boreal = vm.Tabs[1];
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                if (viaMenu)
                {
                    window.OpenTerminalView(boreal, t => new TerminalViewModel(t, () => null));
                    Settle(window);
                    Control header = multi ? window.TerminalViewControl.PaneViews.First(p => p.Model?.Tab == boreal) : window.TerminalViewControl.PaneViews[0];
                    var more = header.FindControl<Button>("MoreButton")!;
                    Click(more);
                    Click(header.FindControl<MenuItem>("TurnOffItem")!);
                }
                else
                {
                    var box = Box(window, boreal);
                    box.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                    box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                Dispatcher.UIThread.RunJobs();
                string? asked = null;
                if (window.OwnedWindows.OfType<ConfirmCloseTabWindow>().FirstOrDefault() is { } dialog)
                {
                    asked = (dialog.DataContext as CloseTabQuestion)?.ToString();
                    var button = answer switch
                    {
                        CloseTabChoice.Cancel => "CancelClose",
                        CloseTabChoice.Save => "ConfirmClose",
                        _ => "ForceClose",
                    };
                    Click(dialog.FindControl<Button>(button)!);
                    Assert.False(dialog.IsVisible);
                }
                if (viaMenu) window.CloseTerminalView();
                Dispatcher.UIThread.RunJobs();
                return new Outcome(boreal.Enabled, boreal.IsClosing, Box(window, boreal).IsChecked, asked);
            }
            finally
            {
                foreach (var op in vm.TabCloses.ToList()) op.Cancel();
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurnOffOnARestingTabUnticksAndClosesItLikeTheCheckbox(bool multi)
    {
        var box = TurnOff(viaMenu: false, Activity.Idle, CloseTabChoice.Cancel, multi);
        var menu = TurnOff(viaMenu: true, Activity.Idle, CloseTabChoice.Cancel, multi);
        Assert.Equal(new Outcome(false, true, false, null), box);
        Assert.Equal(box, menu);
    }

    [Theory]
    [InlineData(CloseTabChoice.Cancel)]
    [InlineData(CloseTabChoice.Save)]
    public void TurnOffOnAWorkingTabAsksTheCheckboxsQuestionWithTheSameOutcome(CloseTabChoice answer)
    {
        var box = TurnOff(viaMenu: false, Activity.Busy, answer, multi: false);
        var menu = TurnOff(viaMenu: true, Activity.Busy, answer, multi: false);
        Assert.NotNull(box.Asked);
        Assert.Equal(answer == CloseTabChoice.Cancel ? new Outcome(true, false, true, box.Asked) : new Outcome(false, true, false, box.Asked), box);
        Assert.Equal(box, menu);
    }

    private sealed record AfterTurnOff(bool Open, bool Emptied, bool EmptyShown, bool NoMirrorShown, bool OtherKept, bool BorealOffered, bool Picked);

    /// <summary>
    /// #466: Stäng av in the ⋮ menu of Boreal's pane, then its session ends as the close finishes. The pane goes back to its empty state
    /// (not "This tab can't be shown here"; since #476 already at the turn-off) and stays so, the other pane keeps its tab and model,
    /// and the empty pane's picker starts a tab again.
    /// </summary>
    private static AfterTurnOff TurnOffToEmpty(bool multi)
    {
        return UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session(multi ? TerminalLayout.SplitHId : TerminalLayout.SingleId);
            var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(boreal, t => new TerminalViewModel(t, () => null));
                Settle(window);
                var view = window.TerminalViewControl;
                var pane = multi ? view.PaneViews.First(p => p.Model?.Tab == boreal) : view.PaneViews[0];
                var index = view.PaneViews.ToList().IndexOf(pane);
                var other = multi ? view.PaneViews.First(p => p.Model?.Tab == atlas).Model : null;
                Click(pane.FindControl<Button>("MoreButton")!);
                Click(pane.FindControl<MenuItem>("TurnOffItem")!);
                Settle(window);
                // The save-and-close finished: the tab's session ended.
                boreal.SetState(TabState.Closed, 0);
                Settle(window);
                pane = view.PaneViews[index];
                var noMirror = pane.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == Loc.Get("terminal.nomirror.title") && t.IsEffectivelyVisible);
                var picker = pane.FindControl<ComboBox>("TabSwitch")!;
                var choices = (picker.ItemsSource as IReadOnlyList<PaneTabChoice>)!;
                var offered = choices.Any(c => c.Tab == boreal) || !multi;
                var otherKept = !multi || ReferenceEquals(view.PaneViews.First(p => p != pane).Model, other) && other?.Tab == atlas;
                var result = new AfterTurnOff(view.IsVisible, window.TerminalPaneModels[index] is null && pane.Model is null,
                    pane.FindControl<StackPanel>("EmptyState")!.IsVisible, noMirror, otherKept, offered, false);
                // A tab can be picked in the empty pane again: Atlas (moved over in the split) or, in the 1-pane view, the running Atlas.
                picker.SelectedItem = choices.First(c => c.Tab == atlas);
                Settle(window);
                return result with { Picked = window.TerminalPaneModels[index]?.Tab == atlas };
            }
            finally
            {
                foreach (var op in vm.TabCloses.ToList()) op.Cancel();
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurnOffLeavesAnEmptyPaneOnceTheTabHasClosed(bool multi)
    {
        Assert.Equal(new AfterTurnOff(true, true, true, false, true, true, true), TurnOffToEmpty(multi));
    }

    private sealed record RealTurnOff(bool EmptiedAtConfirm, bool StillClosing, string? RowProgress, bool OfferedWhileClosing,
        bool EmptyAfterClose, bool Closed, bool OtherKept, bool ShellEnded);

    /// <summary>
    /// #476: Stäng av on a working Codex tab through the real close path: the ⋮ item, the question answered with Save
    /// (<see cref="TabViewModel.RequestUntick"/> then <see cref="TabViewModel.ConfirmUntick"/>), the single-tab
    /// <see cref="CloseAllOperation"/> polling the tab's log and a stand-in shell through /proc, queuing the save turn with the real
    /// bash control script, then closing the shell once the log says the save turn ended. The pane must be empty right after the
    /// confirmation, while the save turn still runs (the row shows its progress); before the fix it kept the old session until the
    /// whole save-and-close had finished, which in use takes minutes or never ends when the close needs the user.
    /// </summary>
    private static RealTurnOff TurnOffThroughTheRealClose(bool multi, string root)
    {
        using var shell = System.Diagnostics.Process.Start("sleep", "60")!;
        try
        {
            return UiSession.Run(() =>
            {
                Loc.Use("sv");
                var vm = Session(multi ? TerminalLayout.SplitHId : TerminalLayout.SingleId, Activity.Busy);
                var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
                var session = new TabSession(System.IO.Path.Combine(root, "session"), DateTime.UtcNow);
                var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{shell.Id}/stat"))!.Value;
                boreal.Session = session;
                boreal.Track = session.NewTrack()!;
                boreal.LaunchedAt = DateTime.UtcNow;
                var logFile = System.IO.Path.Combine(session.Directory, boreal.Track.Id + ".log");
                File.WriteAllText(logFile, $"1 start pid={shell.Id} starttime={start}\n2 cli-start\n3 busy\n");
                boreal.SetState(TabState.Running, null, activity: Activity.Busy);
                var window = new MainWindow(vm) { Width = 1400, Height = 860 };
                window.Show();
                try
                {
                    window.OpenTerminalView(boreal, t => new TerminalViewModel(t, () => null));
                    Settle(window);
                    var view = window.TerminalViewControl;
                    var pane = multi ? view.PaneViews.First(p => p.Model?.Tab == boreal) : view.PaneViews[0];
                    var index = view.PaneViews.ToList().IndexOf(pane);
                    var other = multi ? view.PaneViews.First(p => p.Model?.Tab == atlas).Model : null;
                    Click(pane.FindControl<Button>("MoreButton")!);
                    Click(pane.FindControl<MenuItem>("TurnOffItem")!);
                    Dispatcher.UIThread.RunJobs();
                    var dialog = window.OwnedWindows.OfType<ConfirmCloseTabWindow>().Single();
                    Click(dialog.FindControl<Button>("ConfirmClose")!);
                    var op = vm.TabCloses.Single();
                    // The save turn is queued and the CLI asked to stop: the close is under way, not finished.
                    var until = DateTime.UtcNow.AddSeconds(20);
                    while (op.Tabs[0].Phase != ClosePhase.Saving && DateTime.UtcNow < until)
                    {
                        Dispatcher.UIThread.RunJobs();
                        Thread.Sleep(50);
                    }
                    Settle(window);
                    var emptiedAtConfirm = window.TerminalPaneModels[index] is null && view.PaneViews[index].Model is null
                        && view.PaneViews[index].FindControl<StackPanel>("EmptyState")!.IsVisible;
                    var stillClosing = op.Tabs[0].Phase == ClosePhase.Saving && boreal.HasOpenTerminal && !boreal.Enabled;
                    var progress = boreal.StatusText;
                    var offered = !multi || (view.PaneViews[index].FindControl<ComboBox>("TabSwitch")!.ItemsSource as IReadOnlyList<PaneTabChoice>)!
                        .Any(c => c.Tab == boreal && !c.IsInactive);
                    // The save turn ends as bs_done logs it; the next ticks close the shell and the tab.
                    File.AppendAllText(logFile, $"4 close-save token={op.Tabs[0].Token}\n5 cli-exit rc=0\n");
                    until = DateTime.UtcNow.AddSeconds(20);
                    while (boreal.HasOpenTerminal && DateTime.UtcNow < until)
                    {
                        _ = op.TickAsync();
                        Dispatcher.UIThread.RunJobs();
                        Thread.Sleep(100);
                    }
                    Settle(window);
                    var otherKept = !multi || ReferenceEquals(view.PaneViews.First(p => p.PaneIndex != index).Model, other) && other?.Tab == atlas;
                    return new RealTurnOff(emptiedAtConfirm, stillClosing, progress, offered,
                        window.TerminalPaneModels[index] is null && view.IsVisible, op.Tabs[0].Phase == ClosePhase.Closed && !boreal.HasOpenTerminal,
                        otherKept, shell.WaitForExit(5000));
                }
                finally
                {
                    foreach (var op in vm.TabCloses.ToList()) op.Cancel();
                    window.Close();
                }
            });
        }
        finally
        {
            if (!shell.HasExited) shell.Kill();
            shell.WaitForExit(5000);
        }
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurnOffEmptiesThePaneAtOnceWhileTheRealSaveAndCloseRunsOn(bool multi)
    {
        Assert.Equal(new RealTurnOff(true, true, Loc.Table("sv")["close.phase.Saving"], true, true, true, true, true),
            TurnOffThroughTheRealClose(multi, _root));
    }

    /// <summary>#476: cancelling the turn-off question keeps the pane on the tab and its session.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingTheTurnOffKeepsThePane(bool multi)
    {
        var kept = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session(multi ? TerminalLayout.SplitHId : TerminalLayout.SingleId, Activity.Busy);
            var boreal = vm.Tabs[1];
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(boreal, t => new TerminalViewModel(t, () => null));
                Settle(window);
                var pane = multi ? window.TerminalViewControl.PaneViews.First(p => p.Model?.Tab == boreal) : window.TerminalViewControl.PaneViews[0];
                var model = pane.Model;
                Click(pane.FindControl<Button>("MoreButton")!);
                Click(pane.FindControl<MenuItem>("TurnOffItem")!);
                Dispatcher.UIThread.RunJobs();
                Click(window.OwnedWindows.OfType<ConfirmCloseTabWindow>().Single().FindControl<Button>("CancelClose")!);
                Settle(window);
                return boreal.Enabled && ReferenceEquals(pane.Model, model) && window.TerminalPaneModels.Contains(model) && vm.TabCloses.Count == 0;
            }
            finally { window.Close(); }
        });
        Assert.True(kept);
    }

    [Fact]
    public void TurnOffHasANameThatNamesTheTabAndIsOffForAnUntickedTab()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
                Settle(window);
                var item = window.TerminalViewControl.PaneViews[0].FindControl<MenuItem>("TurnOffItem")!;
                var before = (item.Header as string, AutomationProperties.GetName(item), ToolTip.GetTip(item) as string, item.IsEnabled);
                vm.Tabs[0].Enabled = false;
                Dispatcher.UIThread.RunJobs();
                return (before, item.IsEnabled);
            }
            finally { window.Close(); }
        });
        Assert.Equal(("Stäng av", "Stäng av Atlas", Loc.Get("terminal.turnoff.tip"), true), r.before);
        Assert.False(r.Item2);
    }
}
