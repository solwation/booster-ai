using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace BoosterAI.Tests;

/// <summary>
/// #404: Borderless fullscreen mode (F11 everywhere in MainWindow and popups, without sending to the terminal agent;
/// restoring prior Normal/Maximized state; never overwriting MainWindowSize; unscaled Windows title bar button hidden in
/// fullscreen; top-right header toggle buttons in MainPage, TerminalView and UsageDetailView; terminal layout & CLI grid updates).
/// </summary>
public class FullScreenKeyTests
{
    [Theory]
    [InlineData(Key.F11, KeyModifiers.None, true)]
    [InlineData(Key.F11, KeyModifiers.Meta, true)]
    [InlineData(Key.F11, KeyModifiers.Shift, false)]
    [InlineData(Key.F11, KeyModifiers.Control, false)]
    [InlineData(Key.F11, KeyModifiers.Alt, false)]
    [InlineData(Key.F11, KeyModifiers.Control | KeyModifiers.Shift, false)]
    [InlineData(Key.F10, KeyModifiers.None, false)]
    [InlineData(Key.F12, KeyModifiers.None, false)]
    public void OnlyUnmodifiedF11TogglesFullScreen(Key key, KeyModifiers modifiers, bool expected) =>
        Assert.Equal(expected, MainWindow.IsFullScreenKey(key, modifiers));

    [Fact]
    public void ScreenshotParseReadsFakeFullScreenAndFakeTitleBar()
    {
        var plain = Screenshot.Parse(["--screenshot", "out.png"])!;
        Assert.False(plain.FakeFullScreen);
        Assert.False(plain.FakeTitleBar);

        var both = Screenshot.Parse(["--screenshot", "out.png", "--fake-fullscreen", "--fake-titlebar"])!;
        Assert.True(both.FakeFullScreen);
        Assert.True(both.FakeTitleBar);
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class FullScreenUiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-fullscreen-ui").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public FullScreenUiTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalFocus.Supported = true;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalFocus.Supported = _focus;
        TerminalHider.Supported = _hider;
        TestFolder.Delete(_root);
    }

    private TabSession FakeMirrors(params (string Id, string Output)[] tabs)
    {
        var session = TabSession.Open(Path.Combine(_root, "session-" + Guid.NewGuid().ToString("N")[..6]));
        foreach (var (id, output) in tabs)
        {
            File.WriteAllText(Path.Combine(session.Directory, id + ".log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
            File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)),
                new MirrorHeader("s-" + id, 0, 80, 24, false, null, 0).Format() + output);
        }
        return session;
    }

    private static List<string> Drain(TabSession session, string id, int ms = 80)
    {
        var lines = new List<string>();
        var path = Path.Combine(session.Directory, TabMirror.ControlFile(id));
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            if (File.Exists(path))
            {
                lines.AddRange(File.ReadAllLines(path));
                File.Delete(path);
            }
            Thread.Sleep(5);
        }
        return lines;
    }

    private static string KeyBytes(IEnumerable<string> lines) =>
        string.Concat(lines.Where(l => l.StartsWith("keys ", StringComparison.Ordinal))
            .Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[5..]))));

    private static (int Cols, int Rows)? LastSize(IEnumerable<string> lines)
    {
        (int, int)? last = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith("size ", StringComparison.Ordinal) || line == "size release") continue;
            var parts = line.Split(' ');
            if (parts.Length == 3 && int.TryParse(parts[1], out var c) && int.TryParse(parts[2], out var r))
                last = (c, r);
        }
        return last;
    }

    private static (int Cols, int Rows)? WaitForSize(MainWindow window, TabSession session, string id,
        Func<(int Cols, int Rows), bool>? expected = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            // Layout and the mirror's asynchronous control-file retry must both make progress.
            Settle(window);
            var size = LastSize(Drain(session, id, 20));
            if (size is { } current && (expected is null || expected(current))) return current;
        }
        Assert.Fail("No expected terminal size message arrived within five seconds.");
        return null;
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.TerminalViewControl.Tick();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static MainViewModel MakeSession(TabSession? session, int runningCount = 2, string layout = TerminalLayout.SingleId, bool hidden = true, int zoom = 100)
    {
        TerminalHider.Supported = hidden;
        var vm = new MainViewModel(new AppConfig
        {
            ShowWsl = !hidden,
            TerminalLayout = layout,
            MainZoomPercent = zoom,
            TabStatusChannel = true,
            Notifications = false,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
            ],
        });
        vm.ShowNotification = (_, _, _) => { };
        vm.TerminalHider.Find = _ => 0;
        for (var i = 0; i < Math.Min(runningCount, vm.Tabs.Count); i++)
        {
            var t = vm.Tabs[i];
            t.LaunchedAs = t.ToConfig(forLaunch: true);
            t.Session = session;
            var id = "tab" + (i + 1);
            t.Track = session?.Track(id) ?? new TabTrack("/s/tab-lib.sh", "/s", id);
            t.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    [Fact]
    public void F11TogglesFullScreenAndRestoresPriorNormalOrMaximizedState()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(null, runningCount: 0);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                // Normal -> FullScreen -> Normal
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var fromNormal = window.WindowState;

                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var backToNormal = window.WindowState;

                // Maximized -> FullScreen -> Maximized
                window.WindowState = WindowState.Maximized;
                Settle(window);
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var fromMax = window.WindowState;

                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var backToMax = window.WindowState;

                // FullScreen -> Minimized -> RestoreSizeState restores FullScreen -> F11 restores Maximized
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                window.WindowState = WindowState.Minimized;
                Settle(window);
                window.RestoreSizeState();
                Settle(window);
                var restoredFromMin = window.WindowState;

                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var afterRestoredExit = window.WindowState;

                return (fromNormal, backToNormal, fromMax, backToMax, restoredFromMin, afterRestoredExit);
            }
            finally { window.Close(); }
        });

        Assert.Equal(WindowState.FullScreen, r.fromNormal);
        Assert.Equal(WindowState.Normal, r.backToNormal);
        Assert.Equal(WindowState.FullScreen, r.fromMax);
        Assert.Equal(WindowState.Maximized, r.backToMax);
        Assert.Equal(WindowState.FullScreen, r.restoredFromMin);
        Assert.Equal(WindowState.Maximized, r.afterRestoredExit);
    }

    [Fact]
    public void F11WorksInTerminalViewWithoutSendingToAgentWhileModifiedF11AndF5ReachAgent()
    {
        var session = FakeMirrors(("tab1", "atlas ready"), ("tab2", "boreal ready"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SingleId, hidden: true);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                Drain(session, "tab1", 80);

                var canvas = window.TerminalViewControl.TerminalCanvas;
                canvas.Focus();

                // Plain F11 toggles fullscreen on and off, never reaching the agent.
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var entered1Pane = window.WindowState;

                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var exited1Pane = window.WindowState;
                var sentOnF11 = KeyBytes(Drain(session, "tab1", 100));

                // Shift+F11 and F5 must still go to the agent without toggling fullscreen.
                window.KeyPress(Key.F11, RawInputModifiers.Shift, PhysicalKey.F11, null);
                window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, null);
                Settle(window);
                var stateAfterModified = window.WindowState;
                // The second key follows when the first file has been taken, which a loaded machine may do late (#531).
                var sentOnModified = "";
                for (var until = Environment.TickCount64 + 5000; !sentOnModified.EndsWith("\u001b[15~", StringComparison.Ordinal) && Environment.TickCount64 < until;)
                    sentOnModified += KeyBytes(Drain(session, "tab1", 50));

                // Defense-in-depth directly on a standalone TerminalCanvas (without MainWindow's tunnel handler):
                // unmodified F11 is never encoded/sent to the agent.
                var standaloneCanvas = new TerminalCanvas { Model = window.TerminalModel };
                standaloneCanvas.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F11,
                    KeyModifiers = KeyModifiers.None,
                    Source = standaloneCanvas,
                });
                Settle(window);
                var sentOnDirectCanvas = KeyBytes(Drain(session, "tab1", 80));

                // Multi-pane terminal view: F11 toggles cleanly without sending to focused pane.
                window.Width = 2040;
                window.Height = 960;
                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                Drain(session, "tab1", 60);
                Drain(session, "tab2", 60);

                window.TerminalViewControl.PaneViews[1].TerminalCanvas.Focus();
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var enteredMulti = window.WindowState;
                var sentMulti = KeyBytes(Drain(session, "tab1", 80)) + KeyBytes(Drain(session, "tab2", 80));

                return (entered1Pane, exited1Pane, sentOnF11, stateAfterModified, sentOnModified, sentOnDirectCanvas, enteredMulti, sentMulti);
            }
            finally { window.Close(); }
        });

        Assert.Equal(WindowState.FullScreen, r.entered1Pane);
        Assert.Equal(WindowState.Normal, r.exited1Pane);
        Assert.Equal("", r.sentOnF11);
        Assert.Equal(WindowState.Normal, r.stateAfterModified);
        Assert.Equal("\u001b[23;2~\u001b[15~", r.sentOnModified);
        Assert.Equal("", r.sentOnDirectCanvas);
        Assert.Equal(WindowState.FullScreen, r.enteredMulti);
        Assert.Equal("", r.sentMulti);
    }

    [Fact]
    public void F11WorksInUsageDetailViewAndOpenPopups()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var session = new TabSession(Path.Combine(_root, "popup-f11"), DateTime.Now);
            var vm = MakeSession(null, runningCount: 0);
            var tab = vm.Tabs[0];
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(tab.TrackId!)),
                JsonSerializer.Serialize(new { v = 1, at = now, kind = "question", id = "q1", text = "Proceed?", options = new[] { "Yes" }, free = true }) + "\n");
            vm.UpdateChannel(tab, session.ReadChannel(tab.TrackId!));

            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                // 1. UsageDetailView
                window.OpenUsageDetail(tab);
                Settle(window);
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var inUsage = window.WindowState;
                window.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                window.CloseUsageDetail();
                Settle(window);

                // 2. StatusPeekView popup key forwarding
                var peek = new StatusPeekView { DataContext = tab, ShowsActions = true };
                var peekEvent = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F11, KeyModifiers = KeyModifiers.None, Source = peek };
                window.OnStatusPeekContentKeyDown(peek, peekEvent);
                Settle(window);
                var fromStatusPeek = (window.WindowState, peekEvent.Handled);
                window.SetFullScreen(false);
                Settle(window);

                // 3. QuestionPanel popup key forwarding
                var badge = window.QuestionBadge(tab)!;
                window.ShowQuestions(badge, tab);
                Settle(window);
                var qEvent = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F11, KeyModifiers = KeyModifiers.None, Source = window.QuestionPanel };
                window.QuestionPanel!.RaiseEvent(qEvent);
                Settle(window);
                var fromQuestions = (window.WindowState, qEvent.Handled);
                window.SetFullScreen(false);
                Settle(window);

                // 4. Separate TopLevel popup via ZoomableWindow.ForwardZoomKeys (same path as TerminalView flyouts)
                var separate = new Window { Width = 300, Height = 200 };
                var child = new TextBox();
                ZoomableWindow.ForwardZoomKeys(child, () => window);
                separate.Content = child;
                separate.Show();
                child.Focus();
                separate.KeyPress(Key.F11, RawInputModifiers.None, PhysicalKey.F11, null);
                Settle(window);
                var fromFlyout = window.WindowState;
                separate.Close();

                return (inUsage, fromStatusPeek, fromQuestions, fromFlyout);
            }
            finally { window.Close(); }
        });

        Assert.Equal(WindowState.FullScreen, r.inUsage);
        Assert.Equal((WindowState.FullScreen, true), r.fromStatusPeek);
        Assert.Equal((WindowState.FullScreen, true), r.fromQuestions);
        Assert.Equal(WindowState.FullScreen, r.fromFlyout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MainWindowSizeIsNotOverwrittenWhileInFullScreen(bool initiallyMaximized)
    {
        var sizeFile = Path.Combine(_root, $"main-window-{initiallyMaximized}.json");
        var initial = new MainWindowSize(1240, 720, initiallyMaximized);
        initial.Save(sizeFile);

        var savedAfter = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(null, runningCount: 0);
            var window = new MainWindow(vm);
            window.RememberSize(sizeFile);
            window.Show();
            Settle(window);
            try
            {
                window.ToggleFullScreen();
                Settle(window);
                // Simulate OS resizing client area to full monitor dimensions while in fullscreen.
                window.Width = 1920;
                window.Height = 1080;
                Settle(window);
            }
            finally { window.Close(); }
            return MainWindowSize.Read(sizeFile);
        });

        Assert.Equal(1240, savedAfter.Width);
        Assert.Equal(720, savedAfter.Height);
        Assert.Equal(initiallyMaximized, savedAfter.Maximized);
        Assert.True(savedAfter.FullScreen);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void FullScreenButtonVisibilityLabelsIconsAndClicksMatchBothChromeModes(string language)
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use(language);
            var vm = MakeSession(null, runningCount: 1);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                var enterIcon = window.FindResource("FullScreenIcon");
                var exitIcon = window.FindResource("ExitFullScreenIcon");

                var mainBtn = window.MainFullScreenToggle;
                var mainIcon = (PathShape)mainBtn.Content!;
                var termBtn = window.TerminalViewControl.FindControl<Button>("FullScreenButton")!;
                var usageBtn = window.FindControl<UsageDetailView>("UsageDetail")!.FindControl<Button>("FullScreenButton")!;
                var titleBar = window.CustomTitleBar!;
                var titleBtn = window.TitleBarFullScreenButton!;

                // 1. Default (Linux / non-extended chrome): custom title bar hidden, header buttons visible with enter icon.
                var linuxNormal = (
                    TitleBarVisible: titleBar.IsVisible,
                    MainVisible: mainBtn.IsVisible,
                    TermVisible: termBtn.IsVisible,
                    UsageVisible: usageBtn.IsVisible,
                    IsEnterIcon: ReferenceEquals(mainIcon.Data, enterIcon),
                    Name: AutomationProperties.GetName(mainBtn),
                    Tip: ToolTip.GetTip(mainBtn) as string);

                // Click MainPage header button -> enters fullscreen, icon switches to exit.
                mainBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                var linuxFull = (
                    State: window.WindowState,
                    TitleBarVisible: titleBar.IsVisible,
                    MainVisible: mainBtn.IsVisible,
                    IsExitIcon: ReferenceEquals(mainIcon.Data, exitIcon),
                    Name: AutomationProperties.GetName(mainBtn),
                    Tip: ToolTip.GetTip(mainBtn) as string);

                // Click again -> exits fullscreen.
                mainBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);

                // 2. Custom title bar mode (Windows extended chrome via EnableFakeTitleBar):
                window.EnableFakeTitleBar();
                vm.MainZoomPercent = 150;
                Settle(window);
                var outer = window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ZoomScroll");
                var winNormal = (
                    TitleBarVisible: titleBar.IsVisible,
                    TitleBarHeight: titleBar.Bounds.Height, // must remain unscaled 32 px at 150 % zoom
                    TitleBtnVisible: titleBtn.IsVisible,
                    MainVisible: mainBtn.IsVisible,
                    TermVisible: termBtn.IsVisible,
                    UsageVisible: usageBtn.IsVisible);

                // At 100 % zoom and default 1100x560 with custom title bar, no unwanted scrollbars appear.
                vm.MainZoomPercent = 100;
                Settle(window);
                var winScrollMax = outer.ScrollBarMaximum;

                // Click title bar button -> enters fullscreen: title bar hides completely, header button shows!
                titleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                var winFull = (
                    State: window.WindowState,
                    TitleBarVisible: titleBar.IsVisible,
                    MainVisible: mainBtn.IsVisible,
                    TermVisible: termBtn.IsVisible,
                    UsageVisible: usageBtn.IsVisible,
                    IsExitIcon: ReferenceEquals(mainIcon.Data, exitIcon));

                // Click TerminalView button to exit fullscreen -> title bar comes back, header button hides!
                termBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                var afterTermExit = (window.WindowState, titleBar.IsVisible, mainBtn.IsVisible);

                // Click UsageDetailView button to toggle fullscreen.
                window.SetFullScreen(true);
                Settle(window);
                usageBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                var afterUsageExit = window.WindowState;

                return (linuxNormal, linuxFull, winNormal, winScrollMax, winFull, afterTermExit, afterUsageExit);
            }
            finally { window.Close(); }
        });

        var table = Loc.Table(language);
        Assert.False(r.linuxNormal.TitleBarVisible);
        Assert.True(r.linuxNormal.MainVisible);
        Assert.True(r.linuxNormal.TermVisible);
        Assert.True(r.linuxNormal.UsageVisible);
        Assert.True(r.linuxNormal.IsEnterIcon);
        Assert.Equal(table["fullscreen.enter"], r.linuxNormal.Name);
        Assert.Equal(table["fullscreen.enter.tip"], r.linuxNormal.Tip);

        Assert.Equal(WindowState.FullScreen, r.linuxFull.State);
        Assert.False(r.linuxFull.TitleBarVisible);
        Assert.True(r.linuxFull.MainVisible);
        Assert.True(r.linuxFull.IsExitIcon);
        Assert.Equal(table["fullscreen.exit"], r.linuxFull.Name);
        Assert.Equal(table["fullscreen.exit.tip"], r.linuxFull.Tip);

        Assert.True(r.winNormal.TitleBarVisible);
        Assert.Equal(MainWindow.TitleBarHeight, r.winNormal.TitleBarHeight);
        Assert.True(r.winNormal.TitleBtnVisible);
        Assert.False(r.winNormal.MainVisible);
        Assert.False(r.winNormal.TermVisible);
        Assert.False(r.winNormal.UsageVisible);
        Assert.Equal(default, r.winScrollMax);

        Assert.Equal(WindowState.FullScreen, r.winFull.State);
        Assert.False(r.winFull.TitleBarVisible);
        Assert.True(r.winFull.MainVisible);
        Assert.True(r.winFull.TermVisible);
        Assert.True(r.winFull.UsageVisible);
        Assert.True(r.winFull.IsExitIcon);

        Assert.Equal((WindowState.Normal, true, false), r.afterTermExit);
        Assert.Equal(WindowState.Normal, r.afterUsageExit);
    }

    [Fact]
    public void TerminalViewUpdatesLayoutAndCliGridSizeWhenTogglingFullScreen()
    {
        var session = FakeMirrors(("tab1", "atlas ready"), ("tab2", "boreal ready"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.EnableFakeTitleBar();
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var smallLayout = window.EffectiveTerminalLayout.Id;
                var smallSize = WaitForSize(window, session, "tab1");

                // Enter fullscreen (hiding the 32 px title bar) and grow to fullscreen monitor dimensions:
                // saved split-h layout now fits and both panes send updated CLI sizes.
                window.ToggleFullScreen();
                window.Width = 2040;
                window.Height = 960;
                Settle(window);
                var fullLayout = window.EffectiveTerminalLayout.Id;
                var fullSize1 = WaitForSize(window, session, "tab1", size => size.Rows > smallSize!.Value.Rows);
                var fullSize2 = WaitForSize(window, session, "tab2", size => size.Rows > smallSize!.Value.Rows);

                // Leave fullscreen back to small window: adapts back to single pane and updates tab1 size.
                window.ToggleFullScreen();
                window.Width = 1100;
                window.Height = 560;
                Settle(window);
                var restoredLayout = window.EffectiveTerminalLayout.Id;
                var restoredSize = WaitForSize(window, session, "tab1", size => size == smallSize);

                return (smallLayout, smallSize, fullLayout, fullSize1, fullSize2, restoredLayout, restoredSize);
            }
            finally { window.Close(); }
        });

        Assert.Equal(TerminalLayout.SingleId, r.smallLayout);
        Assert.NotNull(r.smallSize);
        Assert.Equal(TerminalLayout.SplitHId, r.fullLayout);
        Assert.NotNull(r.fullSize1);
        Assert.NotNull(r.fullSize2);
        Assert.True(r.fullSize1!.Value.Rows > r.smallSize!.Value.Rows, $"expected more rows in fullscreen, got {r.fullSize1} vs {r.smallSize}");
        Assert.Equal(TerminalLayout.SingleId, r.restoredLayout);
        Assert.Equal(r.smallSize, r.restoredSize);
    }
}
