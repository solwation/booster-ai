using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Embedded terminal view shortcuts (#405): no permanent bottom hint in 1-pane or multi-pane (PasteNotice still works and
/// takes 0 px when hidden), compact ? header button + F1 toggle, Esc/F1 close returning focus to the terminal, unmodified F1
/// never reaching the agent (while Shift+F1 and F2 still encode), 1-pane vs multi-pane shortcut descriptions, and zoom key
/// forwarding from the shortcuts flyout.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewShortcutsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termshortcuts").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public TerminalViewShortcutsTests()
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

    private static string DrainTyped(TabSession session, string id = "tab1", int ms = 120)
    {
        var path = Path.Combine(session.Directory, TabMirror.ControlFile(id));
        var keys = new StringBuilder();
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            if (File.Exists(path))
            {
                foreach (var l in File.ReadAllLines(path).Where(l => l.StartsWith("keys ", StringComparison.Ordinal)))
                    keys.Append(Encoding.UTF8.GetString(Convert.FromBase64String(l[5..])));
                File.Delete(path);
            }
            Thread.Sleep(5);
        }
        return keys.ToString();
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

    private static MainViewModel MakeSession(TabSession? session, string layout = TerminalLayout.SingleId, string firstLlm = "claude")
    {
        TerminalHider.Supported = false;
        var vm = new MainViewModel(new AppConfig
        {
            ShowWsl = true,
            TerminalLayout = layout,
            Notifications = false,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = firstLlm, Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
            ],
        });
        vm.ShowNotification = (_, _, _) => { };
        for (var i = 0; i < vm.Tabs.Count; i++)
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
    public void NoBottomHintInSingleOrMultiPaneAndPasteNoticeStillShowsAndClears()
    {
        var session = FakeMirrors(("tab1", "aider> "), ("tab2", "codex> "));
        var now = 10_000L;
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, layout: TerminalLayout.SingleId, firstLlm: "aider");
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => session.Mirror(t.TrackId!), () => now));
                Settle(window);
                var view = window.TerminalViewControl;
                // #438: the 1-pane view's paste notice is its pane's, under the terminal, and takes 0 px while hidden.
                var notice = view.PaneViews[0].FindControl<TextBlock>("PasteNotice")!;

                var initialFooterHeight = notice.IsVisible ? notice.Bounds.Height : 0;
                var initialNoticeVisible = notice.IsVisible;

                // Trigger a paste notice (unsupported image paste for aider): notice appears with positive height.
                Assert.False(window.TerminalModel!.PasteImage(s => s.Write([0x89, (byte)'P', (byte)'N', (byte)'G'])));
                Settle(window);
                var noticeVisibleWhenSet = notice.IsVisible;
                var noticeTextWhenSet = notice.Text;
                var footerHeightWithNotice = notice.Bounds.Height;

                // After NoticeTime, PasteNotice hides again and footer returns to 0 px.
                now += (long)TerminalViewModel.NoticeTime.TotalMilliseconds;
                Settle(window);
                var noticeVisibleAfterExpiry = notice.IsVisible;
                var footerHeightAfterExpiry = notice.IsVisible ? notice.Bounds.Height : 0;

                // Multi-pane mode: no bottom hint in TerminalView at all.
                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                var multiHintControl = view.FindControl<TextBlock>("MultiHint");

                return (initialFooterHeight, initialNoticeVisible, noticeVisibleWhenSet, noticeTextWhenSet,
                    footerHeightWithNotice, noticeVisibleAfterExpiry, footerHeightAfterExpiry, multiHintControl);
            }
            finally { window.Close(); }
        });

        Assert.Equal(0, r.initialFooterHeight);
        Assert.False(r.initialNoticeVisible);
        Assert.True(r.noticeVisibleWhenSet);
        Assert.Contains("aider", r.noticeTextWhenSet);
        Assert.True(r.footerHeightWithNotice > 0);
        Assert.False(r.noticeVisibleAfterExpiry);
        Assert.Equal(0, r.footerHeightAfterExpiry);
        Assert.Null(r.multiHintControl);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void ShortcutsButtonIsVisibleInSingleAndMultiPaneWithF1Tooltip(string lang)
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use(lang);
            var vm = MakeSession(session, layout: TerminalLayout.SingleId);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var btn = window.TerminalViewControl.FindControl<Button>("ShortcutsButton")!;
                var singleVisible = btn.IsEffectivelyVisible;
                var tip = ToolTip.GetTip(btn) as string;
                var name = AutomationProperties.GetName(btn);

                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                var multiVisible = btn.IsEffectivelyVisible;
                return (singleVisible, multiVisible, tip, name);
            }
            finally { window.Close(); }
        });

        Assert.True(r.singleVisible);
        Assert.True(r.multiVisible);
        Assert.Equal(Loc.Get("terminal.shortcuts.tip"), r.tip);
        Assert.Contains("F1", r.tip);
        Assert.Equal(Loc.Get("terminal.shortcuts.tip"), r.name);
    }

    [Fact]
    public void ClickingButtonAndF1AndEscToggleFlyoutAndReturnFocusToTerminal()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, layout: TerminalLayout.SingleId);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                DrainTyped(session);
                var view = window.TerminalViewControl;
                var btn = view.FindControl<Button>("ShortcutsButton")!;
                var canvas = view.TerminalCanvas;

                // Click ? button -> flyout opens.
                var at = btn.TranslatePoint(new Point(btn.Bounds.Width / 2, btn.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                var openAfterClick = view.IsShortcutsOpen;

                // Esc closes the flyout and returns focus to the terminal without sending Esc to the agent.
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(window);
                var closedAfterEsc = !view.IsShortcutsOpen;
                var focusedAfterEsc = ReferenceEquals(window.FocusManager?.GetFocusedElement(), canvas);
                var typedAfterEscClose = DrainTyped(session);

                // F1 opens the flyout; F1 again closes it and returns focus to the terminal without sending F1 to the agent.
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                Settle(window);
                var openAfterF1 = view.IsShortcutsOpen;

                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                Settle(window);
                var closedAfterSecondF1 = !view.IsShortcutsOpen;
                var focusedAfterF1Close = ReferenceEquals(window.FocusManager?.GetFocusedElement(), canvas);
                var typedAfterF1 = DrainTyped(session);

                // While flyout is CLOSED, Esc still goes straight to the agent.
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(window);
                var typedWhenClosedEsc = DrainTyped(session);

                // Multi-pane mode: F1 opens and Esc closes returning focus to focused pane 1's canvas.
                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                view.SetFocusedPane(1, focusKeyboard: true);
                Settle(window);
                var pane1Canvas = view.PaneViews[1].TerminalCanvas;

                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                Settle(window);
                var multiOpenAfterF1 = view.IsShortcutsOpen;

                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(window);
                var multiClosedAfterEsc = !view.IsShortcutsOpen;
                var multiFocusedPane1 = ReferenceEquals(window.FocusManager?.GetFocusedElement(), pane1Canvas);

                return (openAfterClick, closedAfterEsc, focusedAfterEsc, typedAfterEscClose,
                    openAfterF1, closedAfterSecondF1, focusedAfterF1Close, typedAfterF1,
                    typedWhenClosedEsc, multiOpenAfterF1, multiClosedAfterEsc, multiFocusedPane1);
            }
            finally { window.Close(); }
        });

        Assert.True(r.openAfterClick);
        Assert.True(r.closedAfterEsc);
        Assert.True(r.focusedAfterEsc);
        Assert.Equal("", r.typedAfterEscClose);
        Assert.True(r.openAfterF1);
        Assert.True(r.closedAfterSecondF1);
        Assert.True(r.focusedAfterF1Close);
        Assert.Equal("", r.typedAfterF1);
        Assert.Equal("\u001b", r.typedWhenClosedEsc);
        Assert.True(r.multiOpenAfterF1);
        Assert.True(r.multiClosedAfterEsc);
        Assert.True(r.multiFocusedPane1);
    }

    [Fact]
    public void TerminalCanvasNeverSendsUnmodifiedF1WhileShiftF1AndF2StillEncode()
    {
        var session = FakeMirrors(("tab1", "prompt> "));
        var (plainF1, shiftF1, plainF2) = UiSession.Run(() =>
        {
            var vm = MakeSession(session);
            using var model = new TerminalViewModel(vm.Tabs[0], () => session.Mirror("tab1"));
            model.Poll();
            DrainTyped(session);

            // Standalone TerminalCanvas outside TerminalView verifies defense-in-depth directly in TerminalCanvas.OnKeyDown.
            var canvas = new TerminalCanvas { Model = model };
            var window = new Window { Width = 600, Height = 400, Content = canvas };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                canvas.Focus();
                Dispatcher.UIThread.RunJobs();

                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                Dispatcher.UIThread.RunJobs();
                var f1 = DrainTyped(session);

                window.KeyPress(Key.F1, RawInputModifiers.Shift, PhysicalKey.F1, null);
                Dispatcher.UIThread.RunJobs();
                var sf1 = DrainTyped(session);

                window.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
                Dispatcher.UIThread.RunJobs();
                var f2 = DrainTyped(session);

                return (f1, sf1, f2);
            }
            finally { window.Close(); }
        });

        Assert.Equal("", plainF1);
        Assert.Equal("\u001b[1;2P", shiftF1);
        Assert.Equal("\u001bOQ", plainF2);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void FlyoutRowsReflectSingleVsMultiPaneBehaviorAndForwardZoomKeys(string lang)
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use(lang);
            var vm = MakeSession(session, layout: TerminalLayout.SingleId);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                view.OpenShortcuts();
                Settle(window);
                var singleRows = view.BuildShortcutRows();

                // Zoom key on ShortcutsPanel forwards to the owning ZoomableWindow (#403).
                var zoomBefore = vm.WindowZoom.Percent;
                var panel = view.FindControl<StackPanel>("ShortcutsPanel")!;
                var zoomEvent = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Add,
                    KeyModifiers = KeyModifiers.Control,
                    Source = panel,
                };
                panel.RaiseEvent(zoomEvent);
                var zoomAfter = vm.WindowZoom.Percent;
                // Reset zoom with Ctrl+0 so 1440x820 fits split-h afterwards.
                panel.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.D0,
                    KeyModifiers = KeyModifiers.Control,
                    Source = panel,
                });
                view.CloseShortcuts();
                Settle(window);

                // Switch to multi-pane: Ctrl+Tab and Ctrl+Shift+A descriptions adapt to multi-pane mode.
                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                view.OpenShortcuts();
                Settle(window);
                var multiRows = view.BuildShortcutRows();
                view.CloseShortcuts();
                Settle(window);

                return (singleRows, multiRows, zoomBefore, zoomAfter, zoomEvent.Handled);
            }
            finally { window.Close(); }
        });

        Assert.Contains(r.singleRows, row => row.Description == Loc.Get("terminal.shortcuts.link") && row.Keys.Any(k => k.Text == Loc.Get("terminal.shortcuts.link.keys")));
        Assert.Equal(11, r.singleRows.Count);
        Assert.Equal(Loc.Get("terminal.shortcuts.switchTab"), r.singleRows[0].Description);
        Assert.Equal(Loc.Get("terminal.shortcuts.paneStep"), r.singleRows[1].Description);
        Assert.Equal(Loc.Get("terminal.shortcuts.paneStep.multi"), r.multiRows[1].Description);
        Assert.Equal(Loc.Get("terminal.shortcuts.agent"), r.singleRows[5].Description);
        Assert.Contains(r.singleRows, row => row.Keys.Any(k => k.Text == "F11") && row.Description == Loc.Get("terminal.shortcuts.fullscreen"));
        Assert.Contains(r.singleRows, row => row.Keys.Any(k => k.Text == "F1") && row.Description == Loc.Get("terminal.shortcuts.help"));

        Assert.Equal(12, r.multiRows.Count);
        Assert.Contains(r.multiRows, row => row.Keys.Any(k => k.Text == "Ctrl+Shift+Enter") && row.Description == Loc.Get("terminal.shortcuts.maximize"));
        Assert.DoesNotContain(r.singleRows, row => row.Keys.Any(k => k.Text == "Ctrl+Shift+Enter"));
        Assert.Equal(Loc.Get("terminal.shortcuts.switchPane"), r.multiRows[0].Description);
        Assert.Equal(Loc.Get("terminal.shortcuts.agent.multi"), r.multiRows[5].Description);

        Assert.True(r.Handled);
        Assert.True(r.zoomAfter > r.zoomBefore);
    }

    /// <summary>#507: with the shortcuts open, one click on Back closes them and goes back, though the closing popup gives the terminal focus.</summary>
    [Fact]
    public void OneClickOnBackCountsWhileTheShortcutsAreOpen() => UiSession.Run(() =>
    {
        var session = FakeMirrors(("tab1", "hej"), ("tab2", "hej"));
        var vm = MakeSession(session);
        var window = new MainWindow(vm) { Width = 1100, Height = 720 };
        window.Show();
        try
        {
            Settle(window);
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var view = window.TerminalViewControl;
            view.OpenShortcuts();
            Settle(window);
            Assert.True(view.IsShortcutsOpen);
            var back = view.FindControl<Button>("BackButton")!;
            var at = back.TranslatePoint(new Point(back.Bounds.Width / 2, back.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            Settle(window);
            Assert.False(view.IsShortcutsOpen);
            window.MouseUp(at, MouseButton.Left);
            Settle(window);
            Assert.False(view.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });
}
