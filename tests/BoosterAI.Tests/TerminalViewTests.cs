using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The embedded terminal view (#367): which clicks open it (the Project cell of a running tab; every show-terminal path while WSL
/// is hidden), what still shows Windows Terminal, closing it, keys and paste reaching the tab's mirror, the size it sets while WSL is
/// hidden and gives back, a tab without a mirror, and a real bs_pty played end to end (late attach, redraw, typing, echo).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public TerminalViewTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalFocus.Supported = true;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalFocus.Supported = _focus;
        TerminalHider.Supported = _hider;
        TestShell.StopLeftovers(_root);
        TestFolder.Delete(_root);
    }

    /// <summary>A session whose tab1 has a mirror: a log with mirror-ready and a screen file holding <paramref name="output"/>.</summary>
    private TabSession FakeMirror(string output, int cols = 80, int rows = 24)
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")),
            new MirrorHeader("s1", 0, cols, rows, false, null, 0).Format() + output);
        return session;
    }

    private static string? Control(TabSession session) =>
        File.Exists(Path.Combine(session.Directory, TabMirror.ControlFile("tab1"))) ? File.ReadAllText(Path.Combine(session.Directory, TabMirror.ControlFile("tab1"))) : null;

    private static string Keys(string text) => "keys " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\n";

    private static Border Row(Window window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("row") && b.DataContext == tab);

    private static Point Center(Visual v, Window window) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Point at)
    {
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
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

    private T Run<T>(Func<MainWindow, MainViewModel, List<TabViewModel>, T> work, bool hidden = false, TabSession? session = null) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        TerminalHider.Supported = hidden;
        var vm = new MainViewModel(new AppConfig { ShowWsl = !hidden, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }] });
        vm.TerminalHider.Find = _ => 0;
        var atlas = vm.Tabs[0];
        atlas.Session = session;
        atlas.Track = session?.Track("tab1") ?? new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        atlas.SetState(TabState.Running, null);
        var window = new MainWindow(vm);
        var shown = new List<TabViewModel>();
        window.TerminalShown += shown.Add;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try { return work(window, vm, shown); }
        finally { window.Close(); }
    });

    [Fact]
    public void TheProjectCellOpensTheViewAndTheRestOfTheRowStillShowsWindowsTerminal()
    {
        var (opened, shownAfterName, shownAfterBackground, mainVisible, backClosed) = Run((window, vm, shown) =>
        {
            var atlas = vm.Tabs[0];
            var opened = new List<TabViewModel>();
            window.TerminalViewOpened += opened.Add;
            var row = Row(window, atlas);
            var name = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name") && t.IsEffectivelyVisible);
            Click(window, Center(name, window));
            var afterName = shown.Count;
            var mainVisible = window.FindControl<Grid>("MainPage")!.IsVisible;
            // Back: the button returns to the main page.
            var back = window.TerminalViewControl.FindControl<Button>("BackButton")!;
            Settle(window);
            Click(window, Center(back, window));
            var closed = window.TerminalViewTab is null && window.FindControl<Grid>("MainPage")!.IsVisible;
            // The row's top padding is plain background: Windows Terminal, as before.
            var top = row.TranslatePoint(new Point(name.TranslatePoint(default, row)!.Value.X + 4, 3), window)!.Value;
            Click(window, top);
            // A row that never started has no terminal: its name opens nothing.
            Click(window, Center(Row(window, vm.Tabs[1]).GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name")), window));
            return (opened, afterName, shown.Count, mainVisible, closed);
        });
        Assert.Equal(["Atlas"], opened.Select(t => t.Name));
        Assert.Equal(0, shownAfterName);
        Assert.False(mainVisible);
        Assert.True(backClosed);
        Assert.Equal(1, shownAfterBackground);
    }

    [Fact]
    public void WhileWslIsHiddenEveryShowTerminalPathOpensTheView()
    {
        var (opened, viewTab) = Run((window, vm, shown) =>
        {
            var opened = new List<TabViewModel>();
            window.TerminalViewOpened += opened.Add;
            var row = Row(window, vm.Tabs[0]);
            Click(window, row.TranslatePoint(new Point(row.Bounds.Width - 60, 3), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            return (opened.Count, window.TerminalViewTab?.Name);
        }, hidden: true);
        Assert.Equal(1, opened);
        Assert.Equal("Atlas", viewTab);
    }

    /// <summary>
    /// Reads and deletes tabN.term as bs_pty does: for <paramref name="ms"/>, and then on until <paramref name="expected"/> holds or
    /// <see cref="TabMirror.GiveUp"/> has passed since the start (the mirror drops what it could not write by then). A line queued behind
    /// a file not yet taken only follows on the mirror's retry timer, which a loaded runner can hold back for hundreds of milliseconds
    /// (#648, the macOS runner), so a message the test expects is waited for instead of looked for within a fixed short time.
    /// </summary>
    private static List<string> Drain(TabSession session, int ms, Func<List<string>, bool>? expected = null)
    {
        var lines = new List<string>();
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        var start = Environment.TickCount64;
        while (true)
        {
            if (ControlFileTaker.Take(path) is { } taken) lines.AddRange(taken);
            var elapsed = Environment.TickCount64 - start;
            if (elapsed >= ms && (expected is null || expected(lines) || elapsed >= TabMirror.GiveUp.TotalMilliseconds)) return lines;
            Thread.Sleep(5);
        }
    }

    private static bool IsSize(string line) => line.StartsWith("size", StringComparison.Ordinal);

    private static string KeyBytes(IEnumerable<string> lines) =>
        string.Concat(lines.Where(l => l.StartsWith("keys ", StringComparison.Ordinal)).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[5..]))));

    [Fact]
    public void AHiddenWindowSlowsTheTimerAndShowingItRestoresTheFullRateAtOnce()
    {
        var session = FakeMirror("hello from the agent");
        var (visibleBefore, hidden, stillHidden, shown) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var view = window.TerminalViewControl;
            var visible = true;
            view.WindowVisible = () => visible;
            view.Tick();
            var visibleBefore = view.TimerInterval;
            visible = false;
            view.Tick();
            var hidden = view.TimerInterval;
            view.Tick();
            var stillHidden = view.TimerInterval;
            visible = true;
            view.WindowVisibilityChanged();
            return (visibleBefore, hidden, stillHidden, view.TimerInterval);
        }, hidden: true, session: session);
        Assert.Equal(TerminalView.Normal, visibleBefore);
        Assert.Equal(TerminalView.Hidden, hidden);
        Assert.Equal(TerminalView.Hidden, stillHidden);
        Assert.Equal(TerminalView.Normal, shown);
        Assert.InRange(TerminalView.Hidden.TotalMilliseconds, 250, 500); // 2-4 Hz
    }

    /// <summary>The window's own probe, on every platform: shown is visible, minimized or hidden is not.</summary>
    [Fact]
    public void TheMainWindowsProbeFollowsMinimizedAndHidden()
    {
        var session = FakeMirror("hello from the agent");
        var (shown, minimized, restored, hidden) = Run((window, vm, _) =>
        {
            vm.SelectedCloseButton = new CloseButtonChoice(CloseButtonPolicy.Exit); // the tray mode would hide the window on Windows
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var probe = window.TerminalViewControl.WindowVisible;
            var shown = probe();
            window.WindowState = WindowState.Minimized;
            var minimized = probe();
            window.WindowState = WindowState.Normal;
            var restored = probe();
            window.Hide();
            return (shown, minimized, restored, probe());
        }, hidden: true, session: session);
        Assert.Equal((true, false, true, false), (shown, minimized, restored, hidden));
    }

    [Fact]
    public void KeysPasteAndTheSizeReachTheMirrorAndCtrlShiftWCloses()
    {
        const string expectedKeys = "hi\r\u001b\t\u0003\u001b[A";
        var session = FakeMirror("hello from the agent");
        var (screen, opening, typed, stillOpen, closedByKey, closing, pace) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var screen = window.TerminalModel!.Emulator.ScreenText();
            // On opening: "alive" (bs_pty polls quickly from now on) and, since WSL is hidden, the size that fits the view. The size
            // waits on the mirror's retry timer until "alive" has been taken; then the full 150 ms still shows a second size if one came.
            var opening = Drain(session, 150, lines => lines.Any(IsSize));
            window.TerminalViewControl.TerminalCanvas.Focus();
            var idlePace = window.TerminalViewControl.FastPace;
            window.KeyTextInput("hi");
            // A key speeds the view's timer up at once, so its echo shows sooner (#385).
            var pace = (idlePace, window.TerminalViewControl.FastPace);
            foreach (var (key, mods, physical) in new[] { (Key.Enter, RawInputModifiers.None, PhysicalKey.Enter), (Key.Escape, RawInputModifiers.None, PhysicalKey.Escape),
                (Key.Tab, RawInputModifiers.None, PhysicalKey.Tab), (Key.C, RawInputModifiers.Control, PhysicalKey.C), (Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp) })
                window.KeyPress(key, mods, physical, null);
            Dispatcher.UIThread.RunJobs();
            var still = window.TerminalViewTab is not null; // Esc went to the agent; it does not close the view
            // Later keys wait on the mirror's retry timer until the first control file has been consumed.
            var typed = Drain(session, 0, lines => KeyBytes(lines).Length >= expectedKeys.Length);
            window.KeyPress(Key.W, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.W, null);
            Dispatcher.UIThread.RunJobs();
            return (screen, opening, typed, still, window.TerminalViewTab is null, Drain(session, 150, lines => lines.Contains("size release")), pace);
        }, hidden: true, session: session);
        Assert.Equal((false, true), pace);
        Assert.StartsWith("hello from the agent", screen);
        Assert.Equal("alive", opening[0]);
        Assert.Matches("^size [0-9]+ [0-9]+$", Assert.Single(opening, IsSize));
        Assert.Equal(expectedKeys, KeyBytes(typed));
        Assert.True(stillOpen);
        Assert.True(closedByKey);
        // Closing gave the CLI its own size back.
        Assert.Equal(["size release"], closing);
    }

    /// <summary>#385: the view counts as typing for a second after a key or a paste (its timer polls faster then), not before.</summary>
    [Fact]
    public void TheViewIsTypingForASecondAfterAKeyOrAPaste()
    {
        var session = FakeMirror("ready");
        var now = 5000L;
        var model = new TerminalViewModel(null, () => session.Mirror("tab1"), () => now);
        var inputs = 0;
        model.Input += () => inputs++;
        Assert.True(model.Poll());
        Assert.False(model.Typing);
        model.Send("a");
        Assert.True(model.Typing);
        now += 999;
        Assert.True(model.Typing);
        now += 1;
        Assert.False(model.Typing);
        model.Paste("text");
        Assert.True(model.Typing);
        Assert.Equal(2, inputs);
    }

    /// <summary>
    /// #380: Ctrl+PageDown/PageUp (and Ctrl+Tab/Ctrl+Shift+Tab) step through the tabs with a terminal in the list's order, round
    /// from the last to the first, skipping a tab without one; the new tab has the keyboard at once, and the shortcut never reaches
    /// the agent while Alt+arrows still do.
    /// </summary>
    /// <summary>The header's colour stripe (#382): the row's colour, the project's on a subtab, following a tab switch and a colour change.</summary>
    [Fact]
    public void TheTitleCarriesTheTabsColour()
    {
        var (atlasShown, changed, sub, boreal, expected) = Run((window, vm, _) =>
        {
            var atlas = vm.Tabs[0];
            Avalonia.Media.Color Stripe()
            {
                Settle(window);
                var border = window.TerminalViewControl.PaneViews[0].FindControl<Border>("TitleColor")!;
                Assert.True(border.IsEffectivelyVisible);
                return ((Avalonia.Media.ISolidColorBrush)border.Background!).Color;
            }
            window.OpenTerminalView(atlas);
            var first = Stripe();
            atlas.NextColor();
            atlas.NextColor(); // twice: the next one is Boreal's
            var next = Stripe();
            var child = vm.AddSubTab(atlas);
            window.OpenTerminalView(child);
            var sub = Stripe();
            window.OpenTerminalView(vm.Tabs.First(t => t.Name == "Boreal"));
            var boreal = Stripe();
            return (first, next, sub, boreal,
                (Avalonia.Media.Color.Parse(atlas.Color), Avalonia.Media.Color.Parse(vm.Tabs.First(t => t.Name == "Boreal").Color)));
        });
        Assert.NotEqual(atlasShown, changed);
        Assert.Equal(expected.Item1, changed);
        Assert.Equal(expected.Item1, sub);
        Assert.Equal(expected.Item2, boreal);
        Assert.NotEqual(expected.Item1, boreal);
    }

    [Fact]
    public void TheTabShortcutStepsRoundTheMainPageAndTheTabsWithATerminalAndKeepsTheKeyboard()
    {
        const string expectedKeys = "\u001b[1;3D\u001b[1;3C\u001b[1;3A";
        var session = FakeMirror("hello from the agent");
        var (steps, focused, typed) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            TerminalHider.Supported = false;
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }, new() { Name = "Cirrus", Directory = "/srv/cirrus", Enabled = true }] });
            var (atlas, cirrus) = (vm.Tabs[0], vm.Tabs[2]);
            atlas.Session = session;
            atlas.Track = session.Track("tab1");
            atlas.SetState(TabState.Running, null);
            cirrus.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab3");
            cirrus.SetState(TabState.Running, null);
            var window = new MainWindow(vm);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                window.OpenTerminalView(atlas);
                Settle(window);
                var steps = new List<string?>();
                var focused = new List<bool>();
                foreach (var (key, mods, physical) in new[] { (Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown),
                    (Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown), (Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown),
                    (Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp), (Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab),
                    (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab), (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab) })
                {
                    window.KeyPress(key, mods, physical, null);
                    Settle(window);
                    steps.Add(window.TerminalViewTab?.Name);
                    // The keyboard is in the view: on the terminal when the tab shows one, else on its pane (#438). The main page
                    // (#387) shows instead of the view.
                    var view = window.TerminalViewControl;
                    if (window.TerminalModel is not { } model) { focused.Add(window.MainPage.IsVisible && !view.IsVisible); continue; }
                    var target = model.HasMirror ? (InputElement)view.TerminalCanvas : view.PaneViews[0];
                    focused.Add(ReferenceEquals(window.FocusManager?.GetFocusedElement(), target));
                }
                // Back on Atlas: Alt+arrows still reach the agent (a word left in its prompt), as does Alt+Up.
                foreach (var (key, physical) in new[] { (Key.Left, PhysicalKey.ArrowLeft), (Key.Right, PhysicalKey.ArrowRight), (Key.Up, PhysicalKey.ArrowUp) })
                    window.KeyPress(key, RawInputModifiers.Alt, physical, null);
                Dispatcher.UIThread.RunJobs();
                return (steps, focused, Drain(session, 0, lines => KeyBytes(lines).Length >= expectedKeys.Length));
            }
            finally { window.Close(); }
        });
        Assert.Equal(["Cirrus", null, "Atlas", null, "Cirrus", null, "Atlas"], steps);
        Assert.All(focused, Assert.True);
        // Only the Alt+arrows reached the agent; no shortcut did.
        Assert.Equal(expectedKeys, KeyBytes(typed));
    }

    [Fact]
    public void ATabWithoutAMirrorSaysSoAndOffersWindowsTerminal()
    {
        var (noMirror, hint) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var view = window.TerminalViewControl;
            var button = view.PaneViews[0].FindControl<Button>("OpenInTerminal")!;
            return (window.TerminalModel!.NoMirror && button.IsEffectivelyVisible, view.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == Loc.Get("terminal.nomirror.title")));
        });
        Assert.True(noMirror);
        Assert.True(hint);
    }

    /// <summary>
    /// #483: while the view waits behind the usage page (suspended, #482) its panes still read their output, so a pane's shell never
    /// blocks on a full pipe; the screen holds what was written meanwhile when the view shows again.
    /// </summary>
    [Fact]
    public void ASuspendedViewKeepsReadingItsPanesOutput()
    {
        var session = FakeMirror("before");
        var screen = Path.Combine(session.Directory, TabMirror.ScreenFile("tab1"));
        var (first, behind, back) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var view = window.TerminalViewControl;
            var model = window.TerminalModel!;
            var first = model.Emulator.ScreenText();
            view.Suspended = true;
            File.AppendAllText(screen, " while hidden");
            view.Tick();
            var behind = model.Emulator.ScreenText();
            view.Suspended = false;
            Settle(window);
            return (first, behind, model.Emulator.ScreenText());
        }, session: session);
        Assert.StartsWith("before", first);
        Assert.StartsWith("before while hidden", behind);
        Assert.StartsWith("before while hidden", back);
    }

    /// <summary>
    /// #381: the header shows the tab's usage meters, the row's own view with its data and warning colour and the row's popup as
    /// tooltip, only while a level is known, and follows a new reading live.
    /// </summary>
    [Fact]
    public void TheHeaderShowsTheTabsUsageOnlyWithAKnownLevelAndFollowsIt()
    {
        var (unknown, first, second) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var now = DateTimeOffset.Now;
            AccountLimits reading = AccountLimits.Unknown;
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }] });
            vm.LimitsClock = () => now;
            vm.AccountLimitsEnabled = true;
            vm.ReadAccountLimits = (_, _, _) => Task.FromResult(reading);
            var atlas = vm.Tabs[0];
            atlas.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            atlas.SetState(TabState.Running, null);
            var window = new MainWindow(vm);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            vm.LimitAnim = new(); // the settled meters, not the change animation (#234)
            try
            {
                (bool Model, bool Shown, double[] Values, string[] Texts, bool Warn, bool Tip) Read()
                {
                    Assert.True(vm.RefreshAccountLimitsAsync(force: true).IsCompletedSuccessfully);
                    Settle(window);
                    var cell = window.TerminalViewControl.PaneViews[0].FindControl<Control>("UsageCell")!;
                    var bars = cell.GetVisualDescendants().OfType<ProgressBar>().ToList();
                    var texts = cell.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("meter-pct")).Select(t => t.Text ?? "").ToArray();
                    return (window.TerminalModel!.Tab!.HasUsageMeters, cell.IsEffectivelyVisible, bars.Select(b => b.Value).ToArray(), texts,
                        bars.Count > 0 && bars[0].Classes.Contains("warn"), ToolTip.GetTip(cell) is ToolTip { Content: StatusPeekView });
                }

                window.OpenTerminalView(atlas);
                var none = Read();
                Assert.True(atlas.HasMeterRows); // the row shows its empty, unknown tracks; the header does not
                reading = new AccountLimits(new LimitWindow(37, now.AddHours(2), 300), new LimitWindow(62, now.AddDays(3), 10080), null, now);
                var known = Read();
                reading = new AccountLimits(new LimitWindow(91, now.AddHours(2), 300), new LimitWindow(64, now.AddDays(3), 10080), null, now.AddSeconds(1));
                now = now.AddSeconds(10);
                var changed = Read();
                return (none, known, changed);
            }
            finally { window.Close(); }
        });
        Assert.False(unknown.Model);
        Assert.False(unknown.Shown);
        Assert.True(first.Model && first.Shown && first.Tip);
        Assert.Equal([37d, 62d], first.Values);
        Assert.Equal(["37 %", "62 %"], first.Texts);
        Assert.False(first.Warn);
        Assert.True(second.Shown);
        Assert.Equal([91d, 64d], second.Values);
        Assert.True(second.Warn);
    }

    /// <summary>An agent without plan limits has no usage meters, in the row or in the header (#381).</summary>
    [Fact]
    public void AnAgentWithoutLimitsShowsNoUsageInTheHeader()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "aider" }] });
        var model = TerminalViewModel.Sample(vm.Tabs[0], noMirror: true);
        Assert.False(model.Tab!.HasMeterRows);
        Assert.False(model.Tab.HasUsageMeters);
    }

    /// <summary>
    /// #371: switching tabs while the view shows (WSL hidden) measures the canvas before the new tab's mirror is attached; that size
    /// is kept and sent once the mirror attaches, not lost until the window is resized.
    /// </summary>
    [Fact]
    public void ASwitchSendsTheSizeMeasuredBeforeTheMirrorAttached()
    {
        var session = FakeMirror("hello from the agent");
        var (sizes, grid) = Run((window, vm, _) =>
        {
            // Another tab with a mirror first, so the canvas already has the size the switch keeps.
            var boreal = vm.Tabs[1];
            boreal.Session = session;
            boreal.Track = session.Track("tab2");
            File.Copy(Path.Combine(session.Directory, "tab1.log"), Path.Combine(session.Directory, "tab2.log"));
            File.Copy(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")), Path.Combine(session.Directory, TabMirror.ScreenFile("tab2")));
            window.OpenTerminalView(boreal);
            Settle(window);
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var canvas = window.TerminalViewControl.TerminalCanvas;
            var grid = canvas.GridSize(canvas.Bounds.Size);
            return (Drain(session, 150, lines => lines.Any(IsSize)).Where(IsSize).ToList(), grid);
        }, hidden: true, session: session);
        Assert.Equal([$"size {grid.Cols} {grid.Rows}"], sizes);
    }

    /// <summary>Reads and takes tabN.term as bs_pty does, at once.</summary>
    private static List<string> Take(TabSession session)
    {
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        return ControlFileTaker.Take(path) ?? [];
    }

    /// <summary>
    /// #371: a CLI that exits leaves the view with no mirror (keys go nowhere and it says so) until a restarted CLI has one; the new CLI
    /// gets the view's held size again, also when the view only sees its new stream (a restart between two looks).
    /// </summary>
    [Fact]
    public void AfterTheCliExitsTheViewShowsNoMirrorAndARestartedCliGetsTheHeldSize()
    {
        var session = FakeMirror("first cli");
        var log = Path.Combine(session.Directory, "tab1.log");
        var screen = Path.Combine(session.Directory, TabMirror.ScreenFile("tab1"));
        long now = 0;
        using var view = new TerminalViewModel(null, () => session.Mirror("tab1"), () => now) { OwnsSize = true };
        view.ViewSize(90, 20);
        view.Poll();
        Assert.True(view.IsLive);
        Assert.StartsWith("first cli", view.Emulator.ScreenText());
        Assert.Contains("size 90 20", Take(session));

        File.AppendAllText(log, "300 cli-exit rc=0\n");
        now += 1000;
        view.Poll();
        Assert.True(view.NoMirror);
        Assert.False(view.HasMirror);
        Assert.False(view.IsLive);
        view.Send("x");
        Assert.Empty(Take(session));

        // An in-place restart: a new CLI under a new bs_pty, a new stream that does not hold the size.
        File.AppendAllText(log, "400 cli-start\n500 mirror-ready protocol=1\n");
        File.WriteAllText(screen, new MirrorHeader("s2", 0, 80, 24, false, null, 0).Format() + "second cli");
        now += 1000;
        view.Poll();
        Assert.False(view.NoMirror);
        Assert.True(view.IsLive);
        Assert.StartsWith("second cli", view.Emulator.ScreenText());
        Assert.Contains("size 90 20", Take(session));

        // A restart the view never saw as an exit: the new stream alone sends the size again.
        File.WriteAllText(screen, new MirrorHeader("s3", 0, 80, 24, false, null, 0).Format() + "third cli");
        now += 30;
        view.Poll();
        Assert.True(view.IsLive);
        Assert.StartsWith("third cli", view.Emulator.ScreenText());
        Assert.Contains("size 90 20", Take(session));
        // Closing gives the size back.
        view.Dispose();
        Assert.Equal(["size release"], Take(session));
    }

    private const string Stub = """
import os, signal, tty, fcntl, termios, struct
keys = b""
def size():
    r, c = struct.unpack("HHHH", fcntl.ioctl(0, termios.TIOCGWINSZ, b"\0" * 8))[:2]
    return c, r
def frame(*_):
    # A full-screen redraw on every size change, as a TUI does.
    c, r = size()
    os.write(1, b"\x1b[2J\x1b[H" + b"frame %dx%d keys=%s\r\n" % (c, r, keys.hex().encode()))
signal.signal(signal.SIGWINCH, frame)
tty.setraw(0)
os.write(1, b"stub-ready\r\n")
while True:
    b = os.read(0, 1024)
    if not b:
        break
    if b == b"!":
        for i in range(12000):
            os.write(1, b"%05d " % i + b"x" * 94 + b"\r\n")
        continue
    keys += b
    os.write(1, b"got:" + b.hex().encode() + b"\r\n")
""";

    /// <summary>
    /// A real bs_pty under script with a stub TUI: a view attached at the start replays the mirror from the CLI's first byte; keys
    /// typed in it reach the CLI and its echo comes back into the view; after 1.2 MB of output a view attached late asks for a redraw
    /// and shows the CLI's whole new frame; while it owns the size the CLI gets the view's size, and closing gives it back. A hangup
    /// of the terminal leaves no process behind.
    /// </summary>
    private static bool CanRunRealTab => OperatingSystem.IsLinux() && File.Exists("/usr/bin/script") && OnPath("python3");

    /// <summary>A real tab: bs_pty under script (101 x 30) running <see cref="Stub"/> as its CLI.</summary>
    private (TabSession Session, TabTrack Track, Process Process) StartRealTab()
    {
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        var track = session.NewTrack()!;
        var tab = new TabConfig { Llm = "codex", Directory = session.Directory };
        string In(string name) => Path.Combine(session.Directory, name);
        File.WriteAllText(In("stub.py"), Stub);
        var body = "codex() { python3 " + Launcher.Quote(In("stub.py")) + "\n}\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("stty rows 30 cols 101 && bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, _root);
        var process = Process.Start(psi)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return (session, track, process);
    }

    /// <summary>Hangs the tab's terminal up and checks that no process is left behind.</summary>
    private void StopRealTab(TabSession session, TabTrack track, Process process)
    {
        var shell = session.ReadLog(track.Id)!.Pid!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(Process.Start("kill", ["-HUP", shell])!.WaitForExit(5000));
        process.Kill();
        Assert.True(process.WaitForExit(15000));
        Assert.True(SpinWait.SpinUntil(() => Leftovers(_root).Count == 0, 15000), string.Join(", ", Leftovers(_root)));
    }

    private static bool Until(TerminalViewModel view, Func<bool> done, int ms = 8000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { view.Poll(); if (done()) return true; Thread.Sleep(10); }
        return false;
    }

    /// <summary>
    /// #371 with a real bs_pty: a view that measured itself before the tab's mirror was attached (a tab switch while WSL is hidden)
    /// sets the CLI's size once it attaches: the header holds it and the CLI draws at that size.
    /// </summary>
    [Fact]
    public void AViewSizedBeforeItsMirrorAttachesSizesTheRealCli()
    {
        if (!CanRunRealTab) return;
        var (session, track, process) = StartRealTab();
        using var _ = process;
        try
        {
            var attach = false;
            using var view = new TerminalViewModel(null, () => attach ? session.Mirror(track.Id) : null) { OwnsSize = true };
            view.Poll();
            view.ViewSize(90, 20);
            Assert.True(view.NoMirror);
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id) is not null, 30000));
            attach = true;
            Assert.True(Until(view, () => session.Mirror(track.Id)?.ReadHeader() is { Held: true, Cols: 90, Rows: 20 }
                && view.Emulator.ScreenText().StartsWith("frame 90x20", StringComparison.Ordinal) && view.Emulator.Cols == 90), view.Emulator.ScreenText());
            view.Dispose();
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id)!.ReadHeader() is { Held: false, Cols: 101, Rows: 30 }, 8000));
            StopRealTab(session, track, process);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }

    [Fact]
    public void ARealTabPlaysInTheViewWithLateAttachRedrawAndTyping()
    {
        if (!CanRunRealTab) return;
        var (session, track, process) = StartRealTab();
        using var _ = process;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id) is not null, 30000));
            using var first = new TerminalViewModel(null, () => session.Mirror(track.Id));
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("stub-ready")), first.Emulator.ScreenText());
            Assert.True(first.IsLive);
            Assert.Equal((101, 30), (first.Emulator.Cols, first.Emulator.Rows));
            // Typing: the keys reach the CLI and its echo is in the view.
            var started = Stopwatch.GetTimestamp();
            first.Send("hi" + TerminalKeys.Enter);
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("got:6869")), first.Emulator.ScreenText());
            _output.WriteLine($"typed to echo in the view: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            // 1.2 MB of output: the file is cut back, so a view that attaches now cannot replay it and asks for a redraw.
            first.Send("!");
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id)?.End() is { Offset: > 12000 * 102 } && session.Mirror(track.Id)!.ReadHeader()!.Base > 0, 15000));
            // The first view fell behind the cut: it starts over with a redraw too, and shows the new frame.
            Assert.True(Until(first, () => first.IsLive && first.Emulator.ScreenText().StartsWith("frame 101x30", StringComparison.Ordinal)), first.Emulator.ScreenText());
            using var late = new TerminalViewModel(null, () => session.Mirror(track.Id));
            Assert.True(Until(late, () => late.IsLive && late.Emulator.ScreenText().StartsWith("frame 101x30 keys=6869", StringComparison.Ordinal)), late.Emulator.ScreenText());
            Assert.DoesNotContain("11999", late.Emulator.ScreenText());
            // While it owns the size (WSL hidden), the CLI gets the view's size; closing gives the terminal's own back.
            late.OwnsSize = true;
            late.ViewSize(90, 20);
            Assert.True(Until(late, () => late.Emulator.ScreenText().StartsWith("frame 90x20", StringComparison.Ordinal) && late.Emulator.Cols == 90 && late.Emulator.Rows == 20), late.Emulator.ScreenText());
            Assert.True(session.Mirror(track.Id)!.ReadHeader()!.Held);
            late.Dispose();
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("frame 101x30") && first.Emulator.Cols == 101));
            Assert.False(session.Mirror(track.Id)!.ReadHeader()!.Held);
            StopRealTab(session, track, process);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }

    private static List<string> Leftovers(string root)
    {
        var found = new List<string>();
        foreach (var dir in Directory.GetDirectories("/proc"))
        {
            try
            {
                var cwd = new DirectoryInfo(Path.Combine(dir, "cwd")).LinkTarget;
                if (cwd == root || cwd?.StartsWith(root + "/", StringComparison.Ordinal) == true)
                    found.Add(Path.GetFileName(dir) + " " + File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ').Trim());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));
}
