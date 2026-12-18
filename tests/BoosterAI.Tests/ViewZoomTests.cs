using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #403: Ctrl+, Ctrl- and Ctrl+0 (plus numpad and layout symbols) window zoom in the CLI view (1-pane and multi-pane
/// <see cref="TerminalView"/>, without sending anything to the agent, updating both multi-pane layout fit and owned CLI
/// grid size) and in the status view (full-window <see cref="UsageDetailView"/> and pinned <see cref="StatusPeekView"/> popup).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ViewZoomTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-viewzoom").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public ViewZoomTests()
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

    /// <summary>
    /// Reads and deletes tabN.term as bs_pty does: for <paramref name="ms"/>, and then on until <paramref name="expected"/> holds or
    /// <see cref="TabMirror.GiveUp"/> has passed since the start (the mirror drops what it could not write by then). A line queued behind
    /// a file not yet taken only follows on the mirror's retry timer, which a loaded runner can hold back for hundreds of milliseconds
    /// (#648, the macOS runner), so a message the test expects is waited for instead of looked for within a fixed short time.
    /// </summary>
    private static List<string> Drain(TabSession session, string id, int ms = 80, Func<List<string>, bool>? expected = null)
    {
        var lines = new List<string>();
        var path = Path.Combine(session.Directory, TabMirror.ControlFile(id));
        var start = Environment.TickCount64;
        IOException? busy = null;
        while (Environment.TickCount64 - start is var elapsed
            && (elapsed < ms || expected is not null && !expected(lines) && elapsed < TabMirror.GiveUp.TotalMilliseconds))
        {
            try
            {
                if (File.Exists(path))
                {
                    // A terminal writer may still hold the file on Windows. Do not lock it out while reading.
                    List<string> batch = [];
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file))
                        while (reader.ReadLine() is { } line) batch.Add(line);
                    File.Delete(path);
                    lines.AddRange(batch); // A failed delete must not duplicate the batch on the next attempt.
                }
                busy = null;
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
            {
                busy = e;
            }
            Thread.Sleep(5);
        }
        if (busy is not null) throw new IOException($"Terminal control file stayed busy for {ms} ms: {path}", busy);
        return lines;
    }

    [Fact]
    public void DrainReadsCommandsWhileAWriterHasTheControlFileOpen()
    {
        var session = FakeMirrors(("tab1", "atlas"));
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(Encoding.UTF8.GetBytes("size 100 30\nkeys eA==\n"));
        writer.Flush();

        var lines = Drain(session, "tab1");

        Assert.Equal(["size 100 30", "keys eA=="], lines);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void DrainReportsAPersistentWindowsSharingViolationWithinItsDeadline()
    {
        if (!OperatingSystem.IsWindows()) return;
        var session = FakeMirrors(("tab1", "atlas"));
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var error = Assert.Throws<IOException>(() => Drain(session, "tab1", ms: 40));
        Assert.Contains("stayed busy for 40 ms", error.Message);
        Assert.IsType<IOException>(error.InnerException);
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

    /// <summary>
    /// Whether the last size sent to tab <paramref name="id"/>'s CLI is the grid its pane asks for now (#648): what a drain after a
    /// zoom waits for. The grid is measured when this is called, on the UI thread.
    /// </summary>
    private static Func<List<string>, bool> SizedToItsPane(MainWindow window, string id)
    {
        var canvas = window.TerminalViewControl.PaneViews.Single(p => p.Model?.Tab?.TrackId == id).TerminalCanvas;
        var grid = canvas.GridSize(canvas.Bounds.Size);
        return lines => LastSize(lines) == grid;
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

    private static double Scale(Window window) =>
        window.GetVisualDescendants().OfType<LayoutTransformControl>().First(c => c.Name == "ZoomHost").LayoutTransform is ScaleTransform t
            ? t.ScaleX : double.NaN;

    private static MainViewModel MakeSession(TabSession? session, int runningCount = 4, string layout = TerminalLayout.SingleId, bool hidden = true, int zoom = 100)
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
                new() { Name = "Cirrus", Directory = "/srv/cirrus", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                new() { Name = "Delta", Directory = "/srv/delta", Llm = "agy", Enabled = true },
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

    [EmbeddedTerminalFact]
    public void OnePaneTerminalViewZoomsOnAllZoomKeysWithoutSendingToAgentAndUpdatesCliSize()
    {
        var session = FakeMirrors(("tab1", "atlas ready"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 1, layout: TerminalLayout.SingleId, hidden: true);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initialSize = LastSize(Drain(session, "tab1", 100, SizedToItsPane(window, "tab1")));
                var canvas = window.TerminalViewControl.TerminalCanvas;
                canvas.Focus();

                var steps = new List<(int Percent, double Scale)>();
                void Press(Key key, RawInputModifiers mods, PhysicalKey physical, string? symbol = null)
                {
                    window.KeyPress(key, mods, physical, symbol);
                    Settle(window);
                    steps.Add((vm.MainZoomPercent, Scale(window)));
                }

                // Every zoom shortcut from the focused TerminalCanvas: +, numpad +, -, numpad -, 0, numpad 0, and Swedish "+" on physical Minus.
                Press(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Press(Key.Add, RawInputModifiers.Control, PhysicalKey.NumPadAdd, "+");
                Press(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                Press(Key.Subtract, RawInputModifiers.Control, PhysicalKey.NumPadSubtract, "-");
                Press(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, "0");
                Press(Key.Subtract, RawInputModifiers.Control, PhysicalKey.NumPadSubtract, "-");
                Press(Key.NumPad0, RawInputModifiers.Control, PhysicalKey.NumPad0, "0");
                Press(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "+"); // layout symbol "+" wins even if Key is OemMinus
                var sentDuringZoom = KeyBytes(Drain(session, "tab1", 100));

                // Zoom out to 75 % -> logical area grows -> owned CLI grid size grows.
                vm.MainZoomPercent = 75;
                Settle(window);
                var zoomedOutSize = LastSize(Drain(session, "tab1", 100, SizedToItsPane(window, "tab1")));

                // Reset back to 100 % via Ctrl+0 -> CLI grid size returns to initial.
                window.KeyPress(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, "0");
                Settle(window);
                var resetSize = LastSize(Drain(session, "tab1", 100, SizedToItsPane(window, "tab1")));

                // At the 50 % limit, Ctrl+- still sends nothing to the agent.
                vm.MainZoomPercent = 50;
                Settle(window);
                Drain(session, "tab1", 60);
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                Settle(window);
                var sentAtMinLimit = KeyBytes(Drain(session, "tab1", 80));

                // AltGr (Ctrl+Alt) never zooms; Ctrl+Shift+- still sends Ctrl+_ (\u001f) to the agent.
                vm.MainZoomPercent = 100;
                Settle(window);
                Drain(session, "tab1", 60);
                window.KeyPress(Key.D0, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.Digit0, "}");
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.Equal, "\\");
                var afterAltGr = vm.MainZoomPercent;
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Minus, "_");
                Settle(window);
                var ctrlUnderscoreSent = KeyBytes(Drain(session, "tab1", 100, lines => KeyBytes(lines).Length > 0));
                var afterCtrlUnderscore = vm.MainZoomPercent;

                // Header button focus also zooms.
                window.TerminalViewControl.FindControl<Button>("BackButton")!.Focus();
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Settle(window);
                var afterHeaderZoom = vm.MainZoomPercent;

                return (steps, sentDuringZoom, initialSize, zoomedOutSize, resetSize, sentAtMinLimit, afterAltGr, ctrlUnderscoreSent, afterCtrlUnderscore, afterHeaderZoom,
                    Saved: ConfigStore.Load().MainZoomPercent);
            }
            finally { window.Close(); }
        });

        Assert.Equal([(110, 1.1), (125, 1.25), (110, 1.1), (100, 1.0), (100, 1.0), (90, 0.9), (100, 1.0), (110, 1.1)], r.steps);
        Assert.Equal("", r.sentDuringZoom);
        Assert.Equal("", r.sentAtMinLimit);
        Assert.NotNull(r.initialSize);
        Assert.NotNull(r.zoomedOutSize);
        Assert.True(r.zoomedOutSize!.Value.Cols > r.initialSize!.Value.Cols && r.zoomedOutSize.Value.Rows > r.initialSize.Value.Rows,
            $"expected larger grid at 75 %, got {r.zoomedOutSize} vs {r.initialSize}");
        Assert.Equal(r.initialSize, r.resetSize);
        Assert.Equal(100, r.afterAltGr);
        Assert.Equal("\u001f", r.ctrlUnderscoreSent);
        Assert.Equal(100, r.afterCtrlUnderscore);
        Assert.Equal(110, r.afterHeaderZoom);
        Assert.Equal(110, r.Saved);
    }

    [Fact]
    public void TerminalViewZoomsWhenFocusIsInEmbeddedQuestionPanel()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var session = new TabSession(Path.Combine(_root, "q-zoom"), DateTime.Now);
            var vm = MakeSession(null, runningCount: 0, layout: TerminalLayout.SingleId, hidden: false);
            var tab = vm.Tabs[0];
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(tab.TrackId!)),
                JsonSerializer.Serialize(new { v = 1, at = now, kind = "question", id = "q1", text = "Explain?", options = Array.Empty<string>(), free = true }) + "\n");
            vm.UpdateChannel(tab, session.ReadChannel(tab.TrackId!));

            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            try
            {
                window.OpenTerminalView(tab);
                Settle(window);
                window.TerminalViewControl.FocusQuestion();
                Settle(window);
                var box = window.FocusManager?.GetFocusedElement() as TextBox;
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Settle(window);
                var afterIn = vm.MainZoomPercent;
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                Settle(window);
                var afterOut = vm.MainZoomPercent;
                return (HasTextBox: box is not null, afterIn, afterOut, Text: box?.Text ?? "");
            }
            finally { window.Close(); }
        });

        Assert.True(r.HasTextBox);
        Assert.Equal(110, r.afterIn);
        Assert.Equal(100, r.afterOut);
        Assert.Equal("", r.Text);
    }

    [EmbeddedTerminalFact]
    public void MultiPaneTerminalViewZoomsWithoutSendingToAgentsAdaptsLayoutAndUpdatesCliSizes()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: TerminalLayout.Grid2x2Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initialLayout = window.EffectiveTerminalLayout.Id;
                var initialPane0Size = LastSize(Drain(session, "tab1", 100, SizedToItsPane(window, "tab1")));
                foreach (var id in new[] { "tab2", "tab3", "tab4" }) Drain(session, id, 60, SizedToItsPane(window, id));

                // Focus pane 0's TerminalCanvas and zoom in twice (100 % -> 110 % -> 125 %, logical 1200x768 -> adapts down from grid-2x2).
                window.TerminalViewControl.PaneViews[0].TerminalCanvas.Focus();
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Settle(window);
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Settle(window);

                var zoomAfterIn = vm.MainZoomPercent;
                var layoutAfterIn = window.EffectiveTerminalLayout.Id;
                var savedStill = vm.TerminalLayout;
                var tab1AfterIn = Drain(session, "tab1", 100);
                var tab2AfterIn = Drain(session, "tab2", 100, lines => lines.Contains("size release"));
                var tab3AfterIn = Drain(session, "tab3", 100);
                var tab4AfterIn = Drain(session, "tab4", 100, lines => lines.Contains("size release"));
                var keysAfterIn = KeyBytes(tab1AfterIn) + KeyBytes(tab2AfterIn) + KeyBytes(tab3AfterIn) + KeyBytes(tab4AfterIn);

                // Ctrl+0 resets zoom to 100 % -> restores grid-2x2 with all 4 panes and sends fresh sizes.
                window.KeyPress(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, "0");
                Settle(window);
                var zoomAfterReset = vm.MainZoomPercent;
                var layoutAfterReset = window.EffectiveTerminalLayout.Id;
                var restoredTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).OrderBy(x => x).ToArray();
                var tab1AfterReset = Drain(session, "tab1", 100, SizedToItsPane(window, "tab1"));
                var tab2AfterReset = Drain(session, "tab2", 100, SizedToItsPane(window, "tab2"));
                var tab3AfterReset = Drain(session, "tab3", 100, SizedToItsPane(window, "tab3"));
                var tab4AfterReset = Drain(session, "tab4", 100, SizedToItsPane(window, "tab4"));
                var keysAfterReset = KeyBytes(tab1AfterReset) + KeyBytes(tab2AfterReset) + KeyBytes(tab3AfterReset) + KeyBytes(tab4AfterReset);

                // Ctrl+- zooms out to 90 % -> logical area grows -> each visible pane sends a larger CLI grid size and zero keys.
                window.TerminalViewControl.PaneViews[0].TerminalCanvas.Focus();
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                Settle(window);
                var zoomAfterOut = vm.MainZoomPercent;
                var tab1AfterOut = Drain(session, "tab1", 100, SizedToItsPane(window, "tab1"));
                var tab2AfterOut = Drain(session, "tab2", 100, SizedToItsPane(window, "tab2"));
                var keysAfterOut = KeyBytes(tab1AfterOut) + KeyBytes(tab2AfterOut);

                return (initialLayout, initialPane0Size, zoomAfterIn, layoutAfterIn, savedStill, keysAfterIn,
                    tab2Released: tab2AfterIn.Contains("size release"),
                    tab4Released: tab4AfterIn.Contains("size release"),
                    zoomAfterReset, layoutAfterReset, restoredTabs, keysAfterReset,
                    resetSizesCount: new[] { tab1AfterReset, tab2AfterReset, tab3AfterReset, tab4AfterReset }.Count(l => LastSize(l) is not null),
                    zoomAfterOut, keysAfterOut,
                    pane0ZoomedOutSize: LastSize(tab1AfterOut),
                    pane1ZoomedOutSize: LastSize(tab2AfterOut));
            }
            finally { window.Close(); }
        });

        Assert.Equal(TerminalLayout.Grid2x2Id, r.initialLayout);
        Assert.Equal(125, r.zoomAfterIn);
        Assert.NotEqual(TerminalLayout.Grid2x2Id, r.layoutAfterIn);
        Assert.Equal(TerminalLayout.Grid2x2Id, r.savedStill);
        Assert.Equal("", r.keysAfterIn);
        Assert.True(r.tab2Released && r.tab4Released);
        Assert.Equal(100, r.zoomAfterReset);
        Assert.Equal(TerminalLayout.Grid2x2Id, r.layoutAfterReset);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.restoredTabs);
        Assert.Equal("", r.keysAfterReset);
        Assert.Equal(4, r.resetSizesCount);
        Assert.Equal(90, r.zoomAfterOut);
        Assert.Equal("", r.keysAfterOut);
        Assert.NotNull(r.initialPane0Size);
        Assert.NotNull(r.pane0ZoomedOutSize);
        Assert.NotNull(r.pane1ZoomedOutSize);
        Assert.True(r.pane0ZoomedOutSize!.Value.Cols > r.initialPane0Size!.Value.Cols && r.pane0ZoomedOutSize.Value.Rows > r.initialPane0Size.Value.Rows,
            $"expected larger pane 0 grid at 90 %, got {r.pane0ZoomedOutSize} vs {r.initialPane0Size}");
    }

    [Fact]
    public void ReopeningTerminalViewAfterZoomingOutWhileHiddenUsesFreshZoomedSize()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var (firstLayout, reopenedLayout) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: TerminalLayout.Grid2x2Id, hidden: false);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var first = window.EffectiveTerminalLayout.Id;
                window.CloseTerminalView();
                Settle(window);

                // Zoom out to 50 % while on the main page (logical size 2200x1120 fits grid-2x2).
                vm.MainZoomPercent = 50;
                Settle(window);

                window.OpenTerminalView(vm.Tabs[0]);
                var reopened = window.EffectiveTerminalLayout.Id;
                return (first, reopened);
            }
            finally { window.Close(); }
        });

        Assert.Equal(TerminalLayout.SingleId, firstLayout);
        Assert.Equal(TerminalLayout.Grid2x2Id, reopenedLayout);
    }

    [Fact]
    public void UsageDetailViewZoomsFromEveryFocusedControlAndWhenNoControlHasFocus()
    {
        var (steps, stayedOpen, saved) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                MainZoomPercent = 100,
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }],
            });
            vm.ShowSampleLimitsForAll();
            vm.ShowSampleUsageHistory();
            vm.Tabs[0].SetState(TabState.Running, null);

            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                window.OpenUsageDetail(vm.Tabs[0]);
                Settle(window);
                var view = window.GetVisualDescendants().OfType<UsageDetailView>().Single();
                var steps = new List<(int Percent, double Scale)>();
                void Press(Key key, PhysicalKey physical, string? symbol = null)
                {
                    window.KeyPress(key, RawInputModifiers.Control, physical, symbol);
                    Settle(window);
                    steps.Add((vm.MainZoomPercent, Scale(window)));
                }

                // 1. Focus on BackButton (initial focus).
                Press(Key.OemPlus, PhysicalKey.Equal, "+");
                // 2. Focus on SpanPicker (ListBox).
                view.FindControl<ListBox>("SpanPicker")!.Focus();
                Press(Key.Add, PhysicalKey.NumPadAdd, "+");
                // 3. Focus on UsageChart.
                Assert.True(view.GetVisualDescendants().OfType<UsageChart>().Single().Focus());
                Press(Key.OemMinus, PhysicalKey.Minus, "-");
                // 4. Focus on ScrollViewer.
                view.FindControl<ScrollViewer>("Scroll")!.Focus();
                Press(Key.Subtract, PhysicalKey.NumPadSubtract, "-");
                // 5. Cleared focus (Window itself receives KeyDown).
                window.FocusManager?.ClearFocus();
                Press(Key.OemPlus, PhysicalKey.Equal, "+");
                Press(Key.D0, PhysicalKey.Digit0, "0");
                Press(Key.OemMinus, PhysicalKey.Minus, "-");
                Press(Key.NumPad0, PhysicalKey.NumPad0, "0");

                return (steps, window.UsageDetailTab == vm.Tabs[0] && view.IsVisible, ConfigStore.Load().MainZoomPercent);
            }
            finally { window.Close(); }
        });

        Assert.Equal([(110, 1.1), (125, 1.25), (110, 1.1), (100, 1.0), (110, 1.1), (100, 1.0), (90, 0.9), (100, 1.0)], steps);
        Assert.True(stayedOpen);
        Assert.Equal(100, saved);
    }

    [Fact]
    public void StatusPeekPopupForwardsZoomKeysWithoutDoubleZoomingAndWorksFromSeparateTopLevel()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                MainZoomPercent = 100,
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }],
            });
            vm.Tabs[0].SetState(TabState.Running, null);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                var target = window.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == vm.Tabs[0]);
                window.OpenStatusPeekForScreenshot(target, vm.Tabs[0]);
                Settle(window);
                var peek = window.GetVisualDescendants().OfType<StatusPeekView>().First();

                // In headless OverlayLayer, pressing Ctrl+/Ctrl-/Ctrl+0 zooms exactly once (never double-zoomed) and keeps popup open.
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                Settle(window);
                var afterOverlayIn = (vm.MainZoomPercent, Scale(window));
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                Settle(window);
                var afterOverlayOut = (vm.MainZoomPercent, Scale(window));

                // Simulate Desktop's separate PopupRoot TopLevel where MainWindow's Tunnel handler never sees the event:
                // StatusPeek's own content handler must zoom MainWindow and mark the event handled.
                var plus = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemPlus, KeyModifiers = KeyModifiers.Control, KeySymbol = "+" };
                window.OnStatusPeekContentKeyDown(peek, plus);
                Settle(window);
                var afterPopupIn = (plus.Handled, vm.MainZoomPercent, Scale(window));

                var minus = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemMinus, KeyModifiers = KeyModifiers.Control, KeySymbol = "-" };
                window.OnStatusPeekContentKeyDown(peek, minus);
                Settle(window);
                var afterPopupOut = (minus.Handled, vm.MainZoomPercent, Scale(window));

                var reset = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.D0, KeyModifiers = KeyModifiers.Control, KeySymbol = "0" };
                vm.MainZoomPercent = 150;
                Settle(window);
                window.OnStatusPeekContentKeyDown(peek, reset);
                Settle(window);
                var afterPopupReset = (reset.Handled, vm.MainZoomPercent, Scale(window));

                var stillOpen = window.GetVisualDescendants().OfType<StatusPeekView>().Any();

                // Verify ForwardZoomKeys across a genuinely separate plain Window TopLevel (same architecture as Desktop PopupRoot).
                var separate = new Window { Width = 300, Height = 200 };
                var child = new Button { Content = "Inside popup" };
                ZoomableWindow.ForwardZoomKeys(child, () => window);
                separate.Content = child;
                separate.Show();
                Dispatcher.UIThread.RunJobs();
                child.Focus();
                try
                {
                    separate.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "+");
                    Settle(window);
                    var afterSeparateIn = vm.MainZoomPercent;
                    separate.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                    Settle(window);
                    var afterSeparateOut = vm.MainZoomPercent;
                    return (afterOverlayIn, afterOverlayOut, afterPopupIn, afterPopupOut, afterPopupReset, stillOpen, afterSeparateIn, afterSeparateOut);
                }
                finally { separate.Close(); }
            }
            finally { window.Close(); }
        });

        Assert.Equal((110, 1.1), r.afterOverlayIn);
        Assert.Equal((100, 1.0), r.afterOverlayOut);
        Assert.Equal((true, 110, 1.1), r.afterPopupIn);
        Assert.Equal((true, 100, 1.0), r.afterPopupOut);
        Assert.Equal((true, 100, 1.0), r.afterPopupReset);
        Assert.True(r.stillOpen);
        Assert.Equal(110, r.afterSeparateIn);
        Assert.Equal(100, r.afterSeparateOut);
    }
}
