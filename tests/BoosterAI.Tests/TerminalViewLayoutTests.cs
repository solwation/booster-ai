using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using static BoosterAI.Tests.MirrorControl;

namespace BoosterAI.Tests;

/// <summary>
/// Headless UI and end-to-end tests for multi-pane terminal layouts (#399): Layout dropdown (enabled/disabled by size),
/// auto-adapt on shrink and restore on grow without overwriting the saved preference, unique tabs & swapping, Ctrl+Tab /
/// Ctrl+PgUp/PgDn pane focus cycling, click-to-focus, Ctrl+Shift+A & compact pane controls, question notification focus,
/// per-pane CLI size ownership & release, shared single timer fast-pace, and real bs_pty key-to-echo latency (1 pane vs 4 active panes).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termlayout-ui").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public TerminalViewLayoutTests(Xunit.Abstractions.ITestOutputHelper output)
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

    private static MainViewModel MakeSession(TabSession? session, int runningCount = 4, string layout = TerminalLayout.SingleId, bool hidden = true)
    {
        TerminalHider.Supported = hidden;
        var vm = new MainViewModel(new AppConfig
        {
            ShowWsl = !hidden,
            TerminalLayout = layout,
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

    // #802: exercise the actual gaps and pointer capture, not just the arithmetic.
    private static void DragDivider(Window window, TerminalPaneView pane, bool horizontal, bool vertical, Vector move)
    {
        var at = pane.TranslatePoint(new Point(horizontal ? pane.Bounds.Width + TerminalLayout.PaneGap / 2 : 30,
            vertical ? pane.Bounds.Height + TerminalLayout.PaneGap / 2 : 30), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(at + move);
        window.MouseUp(at + move, MouseButton.Left);
    }

    [Fact]
    public void CrossingResizesBothAxesAndSurvivesResizeAndRestartUntilLayoutChanges()
    {
        var session = FakeMirrors(("tab1", "A"), ("tab2", "B"), ("tab3", "C"), ("tab4", "D"));
        UiSession.Run(() =>
        {
            var vm = MakeSession(session, layout: TerminalLayout.Grid2x2Id);
            var window = new MainWindow(vm) { Width = 1600, Height = 1050 };
            window.Show();
            Size resized;
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var models = window.TerminalPaneModels.ToArray();
                var panes = window.TerminalViewControl.PaneViews;
                var before = panes[0].Bounds.Size;
                DragDivider(window, panes[0], true, true, new Vector(25, 0));
                Settle(window);
                Assert.Equal(new double[] { 1, 1 }, ConfigStore.Load().TerminalPaneSizes!.Rows);
                DragDivider(window, panes[0], true, true, new Vector(25, -30));
                Settle(window);
                resized = panes[0].Bounds.Size;
                Assert.InRange(resized.Width - before.Width, 49, 51);
                Assert.InRange(resized.Height - before.Height, -31, -29);
                Assert.Equal(resized.Width, panes[2].Bounds.Width);
                Assert.Equal(resized.Height, panes[1].Bounds.Height);
                Assert.Equal(models, window.TerminalPaneModels);
                Assert.NotNull(ConfigStore.Load().TerminalPaneSizes);
                var ratio = resized.Width / panes[1].Bounds.Width;
                window.Width = 1780;
                Settle(window);
                Assert.InRange(panes[0].Bounds.Width / panes[1].Bounds.Width, ratio - .005, ratio + .005);
                window.Width = 950;
                Settle(window);
                Assert.NotEqual(TerminalLayout.Grid2x2, window.EffectiveTerminalLayout);
                window.Width = 1600;
                Settle(window);
                Assert.Equal(resized, panes[0].Bounds.Size);
            }
            finally { window.Close(); }

            var fresh = new MainViewModel(ConfigStore.Load());
            MarkRunning(fresh, session, fresh.Tabs.ToArray());
            var reopened = new MainWindow(fresh) { Width = 1600, Height = 1050 };
            reopened.Show();
            try
            {
                reopened.OpenTerminalView(fresh.Tabs[0]);
                Settle(reopened);
                var panes = reopened.TerminalViewControl.PaneViews;
                Assert.Equal(resized, panes[0].Bounds.Size);
                reopened.SetTerminalLayout(TerminalLayout.ThreeId);
                reopened.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(reopened);
                Assert.Null(ConfigStore.Load().TerminalPaneSizes);
                Assert.InRange(Math.Abs(panes[0].Bounds.Width - panes[1].Bounds.Width), 0, 1);
                Assert.InRange(Math.Abs(panes[0].Bounds.Height - panes[2].Bounds.Height), 0, 1);
            }
            finally { reopened.Close(); }
            return 0;
        });
    }

    [Fact]
    public void ResizingASplitOrASpanningLayoutRespectsZoomMinimumAndWindowOwnership()
    {
        var session = FakeMirrors(("tab1", "A"), ("tab2", "B"), ("tab3", "C"));
        UiSession.Run(() =>
        {
            var vm = MakeSession(session, runningCount: 3, layout: TerminalLayout.ThreeId);
            var window = new MainWindow(vm) { Width = 1600, Height = 1050 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                vm.ZoomOut();
                Settle(window);
                var panes = window.TerminalViewControl.PaneViews;
                var left = panes[0].Bounds;
                var height = panes[1].Bounds.Height;
                DragDivider(window, panes[1], false, true, new Vector(60, 45));
                Settle(window);
                Assert.Equal(left, panes[0].Bounds);
                Assert.InRange((panes[1].Bounds.Height - height) * window.ZoomScale, 43, 47);

                var extra = window.DetachPane(1)!;
                extra.SetLayout(TerminalLayout.SplitHId);
                extra.Width = 1600;
                Settle(window);
                extra.UpdateLayout();
                var pair = extra.View.PaneViews;
                var model = pair[0].Model;
                var first = pair[0].Bounds;
                DragDivider(extra, pair[0], true, false, new Vector(-2000, 80));
                extra.UpdateLayout();
                var (cw, ch) = TerminalCanvas.BaseCellMetrics();
                Assert.InRange(Math.Abs(pair[0].Bounds.Width - TerminalLayout.MinPaneSize(cw, ch).Width), 0, 1);
                Assert.True(pair[0].Bounds.Width < first.Width);
                Assert.Equal(first.Height, pair[0].Bounds.Height);
                Assert.Same(model, pair[0].Model);
                Assert.Equal(TerminalLayout.ThreeId, ConfigStore.Load().TerminalPaneSizes!.LayoutId);
                var resized = pair[0].Bounds;
                extra.SwitchPane(1, model!.Tab!);
                extra.UpdateLayout();
                Assert.Same(model, pair[1].Model);
                Assert.Equal(resized, pair[0].Bounds);
                extra.View.ToggleMaximizedPane(1);
                extra.UpdateLayout();
                var grid = extra.View.FindControl<Grid>("PaneGrid")!;
                Assert.All(grid.Children.OfType<Border>(), b => Assert.False(b.IsVisible));
                Assert.Equal(grid.Bounds.Size, pair[1].Bounds.Size);
                extra.View.RestoreMaximizedPane();
                extra.UpdateLayout();
                Assert.Equal(resized, pair[0].Bounds);
                extra.SetLayout(TerminalLayout.SingleId);
                extra.SetLayout(TerminalLayout.SplitHId);
                extra.UpdateLayout();
                Assert.InRange(Math.Abs(pair[0].Bounds.Width - pair[1].Bounds.Width), 0, 1);
            }
            finally { window.Close(); }
            return 0;
        });
    }


    /// <summary>
    /// #502: four panes whose tabs each write 2 MiB at once. A tick plays only as much as its time allows, shared between the panes
    /// (before, 512 KiB per pane: 11 to 21 ms each), every pane gets its turn in every tick, and each pane's lines arrive in order.
    /// </summary>
    [Theory]
    [InlineData(0)] // real clock
    [InlineData(1)]
    [InlineData(8)] // a fast machine can play more than one pane's byte cap across four panes (#600)
    public void FourStreamingPanesShareEachTicksTimeAndKeepTheirOutputInOrder(int checksPerMs)
    {
        string[] ids = ["tab1", "tab2", "tab3", "tab4"];
        var session = FakeMirrors([.. ids.Select(id => (id, ""))]);
        // Lines of one length, numbered per pane: "tab3 0001234 xxxx…".
        const int lineLength = 64, lines = 2 * 1024 * 1024 / lineLength;
        static string Line(string id, int i) => $"{id} {i:D7} ".PadRight(lineLength - 2, (char)('a' + i % 26)) + "\r\n";
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: TerminalLayout.Grid2x2Id, hidden: false);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var models = view.PaneViews.Select(p => p.Model!).ToArray();
                Assert.Equal(4, models.Length);
                Assert.All(models, m => Assert.True(m.IsLive));
                // A clock that counts work instead of time makes the tick's limit exact on any machine: each look advances it by a fixed fraction of a millisecond.
                var looks = 0L;
                if (checksPerMs > 0)
                    view.Budget = new PlayBudget(clock: () => looks++ * System.Diagnostics.Stopwatch.Frequency / (1000 * checksPerMs));
                foreach (var id in ids)
                    File.AppendAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)), string.Concat(Enumerable.Range(0, lines).Select(i => Line(id, i))));

                // The number of the last whole line a pane shows (the cursor's line is empty), and that all it holds is in order.
                int Played(TerminalViewModel model, string id)
                {
                    var t = model.Emulator;
                    var last = -1;
                    for (var y = -t.ScrollbackCount; y < t.Rows; y++)
                    {
                        var text = t.Line(y).Text();
                        if (text.Length == 0) continue;
                        if (text.Length < lineLength - 2) { Assert.Equal(t.CursorY, y); continue; } // the line being written
                        var number = int.Parse(text.AsSpan(5, 7), System.Globalization.CultureInfo.InvariantCulture);
                        Assert.Equal(Line(id, number).TrimEnd(), text);
                        if (last >= 0) Assert.Equal(last + 1, number);
                        last = number;
                    }
                    return last + 1;
                }

                var played = new int[4];
                var times = new List<double>();
                var most = 0;
                for (var tick = 0; played.Any(p => p < lines); tick++)
                {
                    Assert.True(tick < 20000, "the panes never finished");
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    view.Tick();
                    times.Add(watch.Elapsed.TotalMilliseconds);
                    var total = 0;
                    for (var i = 0; i < 4; i++)
                    {
                        var now = Played(models[i], ids[i]);
                        // No pane waits for another: each plays at least a piece per tick until it is done.
                        Assert.True(now == lines || (now - played[i]) * lineLength >= PlayBudget.Piece - lineLength, $"tick {tick}: pane {i} played {now - played[i]} lines");
                        var bytes = (now - played[i]) * lineLength;
                        Assert.InRange(bytes, 0, TerminalViewModel.MaxPerPoll);
                        total += bytes;
                        played[i] = now;
                    }
                    most = Math.Max(most, total);
                }
                times.Sort();
                return (most, median: times[times.Count / 2], worst: times[^1], ticks: times.Count);
            }
            finally { window.Close(); }
        });
        _output.WriteLine($"{r.ticks} ticks, median {r.median:F1} ms, worst {r.worst:F1} ms, most played in a tick {r.most / 1024} KiB");
        if (checksPerMs > 0)
        {
            // 6 ms of work across all panes, and at most one more per pane: never the 2 MiB (4 x 512 KiB) a tick played before.
            Assert.True(r.most <= (6 * checksPerMs + 4) * PlayBudget.Piece + 4 * lineLength, $"{r.most / 1024} KiB played in one tick");
        }
        else
        {
            // The real clock: a tick's playing ends after 6 ms plus a piece. It was 135 ms per tick before; the margin is for a machine
            // busy with other tests, where a piece alone takes many times longer (the counted clock above is the exact limit).
            Assert.True(r.median < 80, $"median tick {r.median:F1} ms");
        }
    }

    /// <summary>
    /// The panes of a 2-pane view whose models and canvases run on one fake clock, so the typing window (1 s) and the frame limit
    /// (#687) do not depend on how fast the machine runs the test. <paramref name="test"/> gets the view, its pane models and
    /// canvases, a call that appends a line to every pane's mirror, and the clock to advance.
    /// </summary>
    private T WithTwoPanesOnFakeClock<T>(Func<TerminalView, TerminalViewModel[], TerminalCanvas[], Action, Action<long>, T> test)
    {
        var session = FakeMirrors(("tab1", ""), ("tab2", ""));
        return UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: false);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                // Past any frame the real clock marked while the view opened.
                var now = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency + 600_000;
                window.OpenTerminalView(vm.Tabs[0], t => TerminalViewModel.For(t, () => now));
                Settle(window);
                var view = window.TerminalViewControl;
                var models = view.PaneViews.Select(p => p.Model!).ToArray();
                var canvases = view.PaneViews.Select(p => p.FindControl<TerminalCanvas>("Canvas")!).ToArray();
                Assert.Equal(2, models.Length);
                Assert.All(models, m => Assert.True(m.IsLive));
                foreach (var canvas in canvases) canvas.Clock = () => now;
                now += 1000;
                var line = 0;
                void Write()
                {
                    line++;
                    foreach (var id in new[] { "tab1", "tab2" })
                        File.AppendAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)), $"{id} line {line}\r\n");
                }
                return test(view, models, canvases, Write, ms => now += ms);
            }
            finally { window.Close(); }
        });
    }

    /// <summary>
    /// #687: a key in one pane sets the shared timer to the 10 ms pace for a second. Only that pane is polled and drawn at every
    /// tick; the other pane, writing just as much, is polled every third tick (about the normal 33 ms pace) and drawn as often.
    /// </summary>
    [Fact]
    public void TypingInOnePanePollsTheOtherPanesAtAboutTheNormalPace()
    {
        var r = WithTwoPanesOnFakeClock((view, models, canvases, write, advance) =>
        {
            models[0].Send("x");
            Assert.True(view.FastPace);
            var played = new int[2];
            var drawn = new int[2];
            var ticks = 0;
            for (; models[0].Typing; ticks++, advance(10))
            {
                write();
                var versions = models.Select(m => m.Emulator.Version).ToArray();
                var frames = canvases.Select(c => c.Invalidations).ToArray();
                view.Tick();
                Assert.True(view.FastPace);
                for (var i = 0; i < 2; i++)
                {
                    if (models[i].Emulator.Version != versions[i]) played[i]++;
                    if (canvases[i].Invalidations != frames[i]) drawn[i]++;
                }
            }
            // A second after the key the pace is normal again, and every pane is polled at every tick.
            write();
            var after = models.Select(m => m.Emulator.Version).ToArray();
            view.Tick();
            var bothPolled = models.Select((m, i) => m.Emulator.Version != after[i]).ToArray();
            return (ticks, played, drawn, fastAfter: view.FastPace, bothPolled);
        });
        Assert.Equal(100, r.ticks);
        Assert.Equal(r.ticks, r.played[0]);
        Assert.Equal(r.ticks, r.drawn[0]);
        Assert.InRange(r.played[1], r.ticks / TerminalView.FastTurns, r.ticks / TerminalView.FastTurns + 1);
        Assert.Equal(r.played[1], r.drawn[1]);
        Assert.False(r.fastAfter);
        Assert.All(r.bothPolled, Assert.True);
    }

    /// <summary>
    /// #687: a pane nobody types in draws at most every <see cref="TerminalCanvas.MinFrame"/>, however often it is ticked (here
    /// every 10 ms, with new output each time), and still plays every tick's output; a pane typed in draws every change.
    /// </summary>
    [Fact]
    public void APaneNotTypedInDrawsAtMostAtTheNormalPace()
    {
        var r = WithTwoPanesOnFakeClock((view, models, canvases, write, advance) =>
        {
            var now = 0L;
            var frames = new List<long>[] { [], [] };
            var played = new int[2];
            void Ticks(int count)
            {
                for (var tick = 0; tick < count; tick++, now += 10, advance(10))
                {
                    write();
                    var versions = models.Select(m => m.Emulator.Version).ToArray();
                    var drawn = canvases.Select(c => c.Invalidations).ToArray();
                    view.Tick();
                    for (var i = 0; i < 2; i++)
                    {
                        if (models[i].Emulator.Version != versions[i]) played[i]++;
                        if (canvases[i].Invalidations != drawn[i]) frames[i].Add(now);
                    }
                }
            }
            // Nobody types: both panes are polled at every tick, and drawn at most every 25 ms.
            Ticks(100);
            var quiet = (played: played.ToArray(), frames: frames.Select(f => f.ToArray()).ToArray());
            // Typing in the second pane: it draws at every tick (and is polled at every one).
            Array.Clear(played);
            foreach (var f in frames) f.Clear();
            models[1].Send("x");
            Ticks(50);
            return (quiet, typing: (played: played.ToArray(), frames: frames.Select(f => f.ToArray()).ToArray()));
        });
        static long Shortest(long[] times) => times.Zip(times.Skip(1), (a, b) => b - a).Min();
        Assert.Equal(new[] { 100, 100 }, r.quiet.played);
        Assert.All(r.quiet.frames, f =>
        {
            Assert.InRange(f.Length, 30, 34); // 100 ticks 10 ms apart: a frame every 30 ms
            Assert.True(Shortest(f) >= TerminalCanvas.MinFrame.TotalMilliseconds, $"frames {Shortest(f)} ms apart");
        });
        Assert.Equal(50, r.typing.played[1]);
        Assert.Equal(50, r.typing.frames[1].Length);
        Assert.True(Shortest(r.typing.frames[0]) >= TerminalCanvas.MinFrame.TotalMilliseconds);
    }

    [Fact]
    public void LayoutDropdownDisablesLayoutsThatDoNotFitAndPersistsChoice()
    {
        var (smallChoices, largeChoices, savedLayout, paneCount) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
            var vm = MakeSession(session);
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var small = window.TerminalViewControl.BuildLayoutChoices();

                window.Width = 2040;
                window.Height = 960;
                Settle(window);
                var large = window.TerminalViewControl.BuildLayoutChoices();

                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                return (small, large, ConfigStore.Load().TerminalLayout, window.TerminalViewControl.PaneViews.Count);
            }
            finally { window.Close(); }
        });

        Assert.True(smallChoices.Single(c => c.Id == TerminalLayout.SingleId).IsEnabled);
        Assert.All(smallChoices.Where(c => c.Id != TerminalLayout.SingleId), c =>
        {
            Assert.False(c.IsEnabled);
            Assert.True(c.HasDisabledReason);
        });
        Assert.All(largeChoices.Where(c => !c.Spec.Portrait), c => Assert.True(c.IsEnabled, c.Id));
        // A wide 2040x960 window is too short for the portrait-screen layouts (#435).
        Assert.All(largeChoices.Where(c => c.Spec.Portrait), c => Assert.False(c.IsEnabled, c.Id));
        Assert.Equal(TerminalLayout.SplitHId, savedLayout);
        Assert.Equal(2, paneCount);
    }

    [Fact]
    public void PortraitLayoutsShowInATallWindowUnderTheirOwnHeadingAndAdaptWhenItShrinks()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, layout: TerminalLayout.Stack4Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1100, Height = 1900 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var tallLayout = window.EffectiveTerminalLayout.Id;
                var tallTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var paneViews = window.TerminalViewControl.PaneViews.Count;
                var choices = window.TerminalViewControl.BuildLayoutChoices();
                var headers = choices.Where(c => c.HasGroupHeader).Select(c => (c.Id, c.GroupHeader)).ToList();
                var enabled = choices.Where(c => c.IsEnabled).Select(c => c.Id).ToArray();

                // Shorter: 4 stacked no longer fits, 3 stacked does; the saved choice stays.
                window.Height = 1320;
                Settle(window);
                var shorterLayout = window.EffectiveTerminalLayout.Id;
                var saved = vm.TerminalLayout;

                // Back to tall: 4 stacked again with all four tabs.
                window.Height = 1900;
                Settle(window);
                return (tallLayout, tallTabs, paneViews, headers, enabled, shorterLayout, saved, window.EffectiveTerminalLayout.Id,
                    window.TerminalPaneModels.Select(m => m?.Tab?.Name).OrderBy(n => n).ToArray());
            }
            finally { window.Close(); }
        });

        Assert.Equal(TerminalLayout.Stack4Id, r.tallLayout);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.tallTabs);
        Assert.Equal(4, r.paneViews);
        Assert.Equal([(TerminalLayout.Stack3Id, (string?)"Stående skärm")], r.headers);
        Assert.Contains(TerminalLayout.Stack3Id, r.enabled);
        Assert.Contains(TerminalLayout.Stack4Id, r.enabled);
        Assert.DoesNotContain(TerminalLayout.Grid2x3Id, r.enabled);
        Assert.DoesNotContain(TerminalLayout.SplitHId, r.enabled);
        Assert.Equal(TerminalLayout.Stack3Id, r.shorterLayout);
        Assert.Equal(TerminalLayout.Stack4Id, r.saved);
        Assert.Equal(TerminalLayout.Stack4Id, r.Item8);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.Item9);
    }

    [Fact]
    public void ResizeGrowsToShowMoreRunningTabsByWindowShapeWithoutSavingAndAUserPickWins()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            // The debounce never fires on its own here: FlushTerminalAutoLayout runs it, and only after a real resize.
            var delay = MainWindow.AutoLayoutDelay;
            MainWindow.AutoLayoutDelay = TimeSpan.FromMinutes(10);
            var vm = MakeSession(session, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                window.FlushTerminalAutoLayout();
                var opened = window.EffectiveTerminalLayout.Id;
                var openedTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();

                // Maximize on a wide screen: 4 running tabs, the chosen 2 side by side holds 2 -> 2x2 (landscape, fewest panes).
                window.Width = 2040;
                window.Height = 960;
                Settle(window);
                var beforeFlush = window.EffectiveTerminalLayout.Id;
                window.FlushTerminalAutoLayout();
                Settle(window);
                var wide = window.EffectiveTerminalLayout.Id;
                var wideTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var wideNote = ToolTip.GetTip(window.TerminalViewControl.FindControl<Button>("LayoutButton")!) as string;
                var savedWide = (vm.TerminalLayout, ConfigStore.Load().TerminalLayout);

                // Smaller again: the chosen layout shows as many tabs as anything that fits -> back to the chosen layout.
                window.Width = 1440;
                window.Height = 700;
                Settle(window);
                window.FlushTerminalAutoLayout();
                Settle(window);
                var smaller = (window.EffectiveTerminalLayout.Id, window.AutoTerminalLayoutId);

                // Snapped to a tall portrait half: 4 stacked rather than 2x2.
                window.Width = 1100;
                window.Height = 1900;
                Settle(window);
                window.FlushTerminalAutoLayout();
                Settle(window);
                var tall = window.EffectiveTerminalLayout.Id;

                // A second flush without a resize changes nothing.
                window.FlushTerminalAutoLayout();
                var stillTall = window.EffectiveTerminalLayout.Id;

                // The user's pick wins and is saved; no automatic layout remains.
                window.SetTerminalLayout(TerminalLayout.SplitVId);
                Settle(window);
                var picked = (window.EffectiveTerminalLayout.Id, window.AutoTerminalLayoutId, ConfigStore.Load().TerminalLayout);
                return (opened, openedTabs, beforeFlush, wide, wideTabs, wideNote, savedWide, smaller, tall, stillTall, picked);
            }
            finally
            {
                window.Close();
                MainWindow.AutoLayoutDelay = delay;
            }
        });

        Assert.Equal(TerminalLayout.SplitHId, r.opened);
        Assert.Equal(new string?[] { "Atlas", "Boreal" }, r.openedTabs);
        // The normal resolve does not grow by itself; only the debounced check does.
        Assert.Equal(TerminalLayout.SplitHId, r.beforeFlush);
        Assert.Equal(TerminalLayout.Grid2x2Id, r.wide);
        // The panes keep their tabs; the new panes get the other running tabs.
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.wideTabs);
        Assert.Equal(Loc.Format("terminal.layout.tip.grown", TerminalLayout.Get(TerminalLayout.SplitHId).Label, TerminalLayout.Get(TerminalLayout.Grid2x2Id).Label), r.wideNote);
        Assert.Equal((TerminalLayout.SplitHId, TerminalLayout.SplitHId), r.savedWide);
        Assert.Equal((TerminalLayout.SplitHId, (string?)null), r.smaller);
        Assert.Equal(TerminalLayout.Stack4Id, r.tall);
        Assert.Equal(TerminalLayout.Stack4Id, r.stillTall);
        Assert.Equal((TerminalLayout.SplitVId, (string?)null, TerminalLayout.SplitVId), r.picked);
    }

    [Fact]
    public void TabsStartingWithoutAResizeNeverChangeTheChosenLayout()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 2040, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                for (var i = 2; i < 4; i++)
                {
                    var t = vm.Tabs[i];
                    t.LaunchedAs = t.ToConfig(forLaunch: true);
                    t.Session = session;
                    t.Track = session.Track("tab" + (i + 1));
                    t.SetState(TabState.Running, null, activity: Activity.Idle);
                }
                Settle(window);
                window.FlushTerminalAutoLayout();
                Settle(window);
                var afterStart = (window.EffectiveTerminalLayout.Id, window.AutoTerminalLayoutId);

                // Closing and reopening the view without a resize keeps the chosen layout too.
                window.CloseTerminalView();
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                window.FlushTerminalAutoLayout();
                return (afterStart, window.EffectiveTerminalLayout.Id);
            }
            finally { window.Close(); }
        });

        Assert.Equal((TerminalLayout.SplitHId, (string?)null), r.afterStart);
        Assert.Equal(TerminalLayout.SplitHId, r.Item2);
    }

    [Fact]
    public void ShrinkingAdaptsLayoutKeepingFocusedPaneAndReleasesHiddenSizesAndGrowingRestores()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, layout: TerminalLayout.Grid2x2Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initialTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                // Drain initial alive/size commands.
                foreach (var id in new[] { "tab1", "tab2", "tab3", "tab4" }) Drain(session, id, 60, SizedToItsPane(window, id));

                // Focus pane 2 (Cirrus), then shrink to 2-pane width (too short for 2 rows).
                window.TerminalViewControl.SetFocusedPane(2);
                Settle(window);
                window.Width = 1440;
                window.Height = 700;
                Settle(window);
                var afterShrink2Layout = window.EffectiveTerminalLayout.Id;
                var afterShrink2Tabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var afterShrink2Focused = window.TerminalViewTab?.Name;
                var releasedOn2 = (Boreal: Drain(session, "tab2", 80, Released), Delta: Drain(session, "tab4", 80, Released));

                // Shrink further to default 1100x560 -> adapts to 1 pane showing Cirrus; Atlas releases size.
                window.Width = 1100;
                window.Height = 560;
                Settle(window);
                var afterShrink1Layout = window.EffectiveTerminalLayout.Id;
                var afterShrink1Tab = window.TerminalViewTab?.Name;
                var releasedOn1 = Drain(session, "tab1", 80, Released);
                var savedStill = vm.TerminalLayout;

                // Grow back to 1500x960 -> automatically restores 2x2 with all 4 remembered tabs and no duplicates.
                window.Width = 1500;
                window.Height = 960;
                Settle(window);
                var restoredLayout = window.EffectiveTerminalLayout.Id;
                var restoredTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var restoredFocused = window.TerminalViewTab?.Name;

                return (initialTabs, afterShrink2Layout, afterShrink2Tabs, afterShrink2Focused, releasedOn2,
                    afterShrink1Layout, afterShrink1Tab, releasedOn1, savedStill, restoredLayout, restoredTabs, restoredFocused);
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.initialTabs);
        Assert.Equal(TerminalLayout.SplitHId, r.afterShrink2Layout);
        Assert.Equal(new string?[] { "Atlas", "Cirrus" }, r.afterShrink2Tabs);
        Assert.Equal("Cirrus", r.afterShrink2Focused);
        Assert.Contains("size release", r.releasedOn2.Boreal);
        Assert.Contains("size release", r.releasedOn2.Delta);
        Assert.Equal(TerminalLayout.SingleId, r.afterShrink1Layout);
        Assert.Equal("Cirrus", r.afterShrink1Tab);
        Assert.Contains("size release", r.releasedOn1);
        Assert.Equal(TerminalLayout.Grid2x2Id, r.savedStill);
        Assert.Equal(TerminalLayout.Grid2x2Id, r.restoredLayout);
        Assert.Equal("Cirrus", r.restoredFocused);
        Assert.Equal(4, r.restoredTabs.Distinct().Count());
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.restoredTabs.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void PickingAnAlreadyShownTabSwapsPanesDirectlyWithoutLosingStateOrDuplicating()
    {
        var session = FakeMirrors(("tab1", "atlas screen"), ("tab2", "boreal screen"), ("tab3", "cirrus screen"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 3, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var m0Before = window.TerminalPaneModels[0];
                var m1Before = window.TerminalPaneModels[1];
                Drain(session, "tab1", 60, SizedToItsPane(window, "tab1"));
                Drain(session, "tab2", 60, SizedToItsPane(window, "tab2"));

                // Pick Boreal (currently in pane 1) in pane 0 -> swap!
                window.SwitchPaneTab(0, vm.Tabs[1]);
                Settle(window);
                var m0After = window.TerminalPaneModels[0];
                var m1After = window.TerminalPaneModels[1];
                var swappedSameObjects = ReferenceEquals(m0After, m1Before) && ReferenceEquals(m1After, m0Before);

                // Pick Cirrus (not shown yet) in pane 1 -> replaces Atlas and releases Atlas's size.
                window.SwitchPaneTab(1, vm.Tabs[2]);
                Settle(window);
                var afterReplace = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var atlasReleased = Drain(session, "tab1", 100, Released);
                return (swappedSameObjects, m0After?.Tab?.Name, m1After?.Tab?.Name, afterReplace, atlasReleased);
            }
            finally { window.Close(); }
        });

        Assert.True(r.swappedSameObjects);
        Assert.Equal("Boreal", r.Item2);
        Assert.Equal("Atlas", r.Item3);
        Assert.Equal(new string?[] { "Boreal", "Cirrus" }, r.afterReplace);
        Assert.Contains("size release", r.atlasReleased);
    }

    [Fact]
    public void FewerRunningTabsThanPanesLeavesCalmEmptyPlaceholdersAndTabRemovalIsGraceful()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var (initial, emptyVisible, afterRemove, stillOpen) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.Grid2x2Id, hidden: false);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initial = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var emptyVisible = window.TerminalViewControl.PaneViews[2].FindControl<StackPanel>("EmptyState")!.IsVisible
                    && window.TerminalViewControl.PaneViews[3].FindControl<StackPanel>("EmptyState")!.IsVisible;

                // Removing Boreal clears pane 1 cleanly while Atlas stays live.
                vm.Tabs.Remove(vm.Tabs[1]);
                Settle(window);
                return (initial, emptyVisible, window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray(), window.TerminalViewControl.IsVisible);
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Atlas", "Boreal", null, null }, initial);
        Assert.True(emptyVisible);
        Assert.Equal(new string?[] { "Atlas", null, null, null }, afterRemove);
        Assert.True(stillOpen);
    }

    [Fact]
    public void ShortcutsCyclePaneFocusInMultiPaneModeClickFocusesAndCtrlShiftWCloses()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: TerminalLayout.Grid2x2Id, hidden: false);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var visited = new List<(int Pane, string? Tab, bool OnCanvas)>();
                void Press(Key key, RawInputModifiers mods, PhysicalKey phys)
                {
                    window.KeyPress(key, mods, phys, null);
                    Settle(window);
                    var p = view.FocusedPaneIndex;
                    visited.Add((p, window.TerminalViewTab?.Name, ReferenceEquals(window.FocusManager?.GetFocusedElement(), view.PaneViews[p].TerminalCanvas)));
                }

                // Forward wrap around 0 -> 1 -> 2 -> 3 -> 0 without leaving terminal view or changing pane tabs.
                Press(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab);
                Press(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown);
                Press(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab);
                Press(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown);
                // Backward wrap 0 -> 3 -> 2.
                Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab);
                Press(Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp);

                var paneTabsUnchanged = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();

                // Clicking inside pane 1 focuses pane 1.
                var p1 = view.PaneViews[1].TerminalCanvas;
                var at = p1.TranslatePoint(new Point(p1.Bounds.Width / 2, p1.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                var afterClick = (view.FocusedPaneIndex, view.PaneViews[1].IsPaneFocused, !view.PaneViews[2].IsPaneFocused, window.TerminalViewTab?.Name);

                // Ctrl+Shift+A opens the focused pane's agent menu.
                window.KeyPress(Key.A, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.A, null);
                Settle(window);
                var picker = window.OwnedWindows.OfType<AgentModelPickerWindow>().Single();
                var agentMenuOpen = picker.IsVisible && picker.Model.Tab == window.TerminalViewTab;
                picker.Close(false);
                Settle(window);

                // Ctrl+Shift+W closes the entire multi-pane view.
                window.KeyPress(Key.W, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.W, null);
                Settle(window);
                var closed = !view.IsVisible && window.MainPage.IsVisible && window.TerminalViewTab is null;
                return (visited, paneTabsUnchanged, afterClick, agentMenuOpen, closed);
            }
            finally { window.Close(); }
        });

        Assert.Equal([(1, "Boreal", true), (2, "Cirrus", true), (3, "Delta", true), (0, "Atlas", true), (3, "Delta", true), (2, "Cirrus", true)], r.visited);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.paneTabsUnchanged);
        Assert.Equal((1, true, true, "Boreal"), r.afterClick);
        Assert.True(r.agentMenuOpen);
        Assert.True(r.closed);
    }

    /// <summary>#532: a pane fills the pane grid until the cross, the menu or Ctrl+Shift+Enter brings the same layout back; nothing is saved.</summary>
    [Fact]
    public void MaximizedPaneFillsTheViewAndRestoresTheSameLayoutWithoutSaving()
    {
        string[] ids = ["tab1", "tab2", "tab3", "tab4"];
        var session = FakeMirrors([.. ids.Select(id => (id, "hej " + id))]);
        UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: TerminalLayout.Grid2x2Id);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var grid = view.FindControl<Grid>("PaneGrid")!;
                var models = window.TerminalPaneModels.ToArray();
                var bounds = view.PaneViews.Select(p => p.Bounds).ToArray();
                var saved = vm.TerminalPaneTabs.ToArray();
                void Toggle()
                {
                    window.KeyPress(Key.Enter, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Enter, null);
                    Settle(window);
                }
                void AssertMaximized(int index)
                {
                    Assert.True(view.IsPaneMaximized);
                    Assert.Equal(index, view.FocusedPaneIndex);
                    Assert.Equal([index], view.PaneViews.Where(p => p.IsVisible).Select(p => p.PaneIndex));
                    Assert.Equal(grid.Bounds.Size, view.PaneViews[index].Bounds.Size);
                    Assert.True(view.PaneViews[index].FindControl<Button>("RestoreLayoutButton")!.IsEffectivelyVisible);
                    Assert.True(view.PaneViews[index].TerminalCanvas.IsFocused);
                }
                void AssertRestored()
                {
                    Assert.False(view.IsPaneMaximized);
                    Assert.All(view.PaneViews, p => Assert.True(p.IsVisible && !p.IsMaximized));
                    Assert.Equal(bounds, view.PaneViews.Select(p => p.Bounds));
                    Assert.Equal(models, window.TerminalPaneModels);
                    Assert.Equal(TerminalLayout.Grid2x2Id, vm.TerminalLayout);
                    Assert.Equal(saved, vm.TerminalPaneTabs);
                }

                // The menu of pane 2 maximizes that pane, also when another pane had the focus; its cross restores the layout.
                var item = ((MenuFlyout)view.PaneViews[2].FindControl<Button>("MoreButton")!.Flyout!).Items.OfType<MenuItem>().Single(i => i.Name == "MaximizeItem");
                Assert.True(item.IsVisible);
                Assert.Equal("Maximera", item.Header);
                item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Settle(window);
                AssertMaximized(2);
                Assert.Equal("Återställ layouten", item.Header);
                var cross = view.PaneViews[2].FindControl<Button>("RestoreLayoutButton")!;
                var at = cross.TranslatePoint(new Point(cross.Bounds.Width / 2, cross.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                AssertRestored();

                // The shortcut toggles the active pane, and moving the focus shows the next pane maximized.
                Toggle();
                AssertMaximized(2);
                window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
                Settle(window);
                AssertMaximized(3);

                // A window too small for the layout keeps the hidden panes; back at its size the same layout returns.
                window.Width = 900;
                window.Height = 600;
                Settle(window);
                AssertMaximized(3);
                Assert.Equal(models, window.TerminalPaneModels);
                window.Width = 1500;
                window.Height = 960;
                Settle(window);
                Toggle();
                AssertRestored();

                // Restored in a window that is too small, the layout adapts as after any resize.
                Toggle();
                window.Width = 900;
                window.Height = 600;
                Settle(window);
                Toggle();
                Assert.False(view.IsPaneMaximized);
                Assert.True(view.EffectiveLayout.PaneCount < 4);
                Assert.Equal(TerminalLayout.Grid2x2Id, vm.TerminalLayout);
                Assert.Equal(saved, vm.TerminalPaneTabs);
                window.Width = 1500;
                window.Height = 960;
                Settle(window);
                Assert.Equal(4, view.PaneViews.Count);

                // Picking a layout ends it, also the layout already shown, and one pane has nothing to maximize.
                Toggle();
                Assert.True(view.IsPaneMaximized);
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(window);
                Assert.False(view.IsPaneMaximized);
                Assert.All(view.PaneViews, p => Assert.True(p.IsVisible));
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Settle(window);
                Toggle();
                Assert.False(view.IsPaneMaximized);
                Assert.False(((MenuFlyout)view.PaneViews[0].FindControl<Button>("MoreButton")!.Flyout!).Items.OfType<MenuItem>().Single(i => i.Name == "MaximizeItem").IsVisible);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void PerPaneOwnsSizeSendsDistinctSizesAndReleasesOnShowWslOrCloseAndSharedTimerSpeedsUp()
    {
        static bool IsSize(string line) => line.StartsWith("size ", StringComparison.Ordinal);

        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var p0Sizes = Drain(session, "tab1", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();
                var p1Sizes = Drain(session, "tab2", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();

                // Typing in pane 1 speeds up the single shared timer.
                var idlePace = window.TerminalViewControl.FastPace;
                window.TerminalPaneModels[1]!.Send("x");
                var fastPace = window.TerminalViewControl.FastPace;

                // Turning ShowWsl on (TerminalsHidden = false) releases size on BOTH panes.
                vm.ShowWsl = true;
                Settle(window);
                var r0 = Drain(session, "tab1", 0, Released);
                var r1 = Drain(session, "tab2", 0, Released);
                return (p0Sizes, p1Sizes, idlePace, fastPace, r0, r1);
            }
            finally { window.Close(); }
        });

        Assert.Single(r.p0Sizes);
        Assert.Single(r.p1Sizes);
        Assert.Matches("^size [0-9]+ [0-9]+$", r.p0Sizes[0]);
        Assert.Matches("^size [0-9]+ [0-9]+$", r.p1Sizes[0]);
        Assert.False(r.idlePace);
        Assert.True(r.fastPace);
        Assert.Contains("size release", r.r0);
        Assert.Contains("size release", r.r1);
    }

    [Fact]
    public void WindowlessTabsKeepTheirSizeOnWindowsAndLinux()
    {
        using var vm = MakeSession(null, runningCount: 0);
        var headlessTab = vm.Tabs[0];
        headlessTab.Track = new TabTrack("lib", "/s", "tab1", Headless: true);
        var windowedTab = vm.Tabs[1];
        windowedTab.Track = new TabTrack("lib", "/s", "tab2", Headless: false);
        var legacyTab = vm.Tabs[2];
        legacyTab.Track = new TabTrack("lib", "/s", "tab3", Headless: null);
        var untrackedTab = vm.Tabs[3];

        // When hider is unsupported, no tab owns size on either platform.
        Assert.False(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: true, hiderSupported: false, isWindows: false));
        Assert.False(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: true, hiderSupported: false, isWindows: true));

        // On Linux, Headless=true always owns size and Headless=false never does, regardless of global ShowWsl/TerminalsHidden.
        Assert.True(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: true, hiderSupported: true, isWindows: false));
        Assert.True(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: false, hiderSupported: true, isWindows: false));
        Assert.False(MainWindow.OwnsTerminalSizeFor(windowedTab, terminalsHidden: true, hiderSupported: true, isWindows: false));
        Assert.False(MainWindow.OwnsTerminalSizeFor(windowedTab, terminalsHidden: false, hiderSupported: true, isWindows: false));

        // On Linux, legacy tracks (Headless=null) and untracked tabs fall back to global TerminalsHidden.
        Assert.True(MainWindow.OwnsTerminalSizeFor(legacyTab, terminalsHidden: true, hiderSupported: true, isWindows: false));
        Assert.False(MainWindow.OwnsTerminalSizeFor(legacyTab, terminalsHidden: false, hiderSupported: true, isWindows: false));
        Assert.True(MainWindow.OwnsTerminalSizeFor(untrackedTab, terminalsHidden: true, hiderSupported: true, isWindows: false));
        Assert.False(MainWindow.OwnsTerminalSizeFor(untrackedTab, terminalsHidden: false, hiderSupported: true, isWindows: false));

        // Windows Terminal tabs still follow the global setting. Windowless tabs always own their size.
        Assert.True(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: true, hiderSupported: true, isWindows: true));
        Assert.True(MainWindow.OwnsTerminalSizeFor(headlessTab, terminalsHidden: false, hiderSupported: true, isWindows: true));
        Assert.True(MainWindow.OwnsTerminalSizeFor(windowedTab, terminalsHidden: true, hiderSupported: true, isWindows: true));
        Assert.False(MainWindow.OwnsTerminalSizeFor(windowedTab, terminalsHidden: false, hiderSupported: true, isWindows: true));
        Assert.True(MainWindow.OwnsTerminalSizeFor(legacyTab, terminalsHidden: true, hiderSupported: true, isWindows: true));
        Assert.False(MainWindow.OwnsTerminalSizeFor(legacyTab, terminalsHidden: false, hiderSupported: true, isWindows: true));
    }

    [Fact]
    public void OnLinuxPaneSizeOwnershipFollowsEachTabsHeadlessStateAcrossShowWslToggleAndTrackChange()
    {
        static bool IsSize(string line) => line.StartsWith("size ", StringComparison.Ordinal) && line != "size release";

        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "atlas-restarted"), ("tab4", "boreal-restarted"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            vm.Tabs[0].Track = vm.Tabs[0].Track! with { Headless = true };
            vm.Tabs[1].Track = vm.Tabs[1].Track! with { Headless = false };
            var window = new MainWindow(vm) { Width = 1440, Height = 820, IsWindowsTerminalPlatform = () => false };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var p0InitialOwns = window.TerminalPaneModels[0]!.OwnsSize;
                var p1InitialOwns = window.TerminalPaneModels[1]!.OwnsSize;
                var p0InitialSizes = Drain(session, "tab1", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();
                var p1InitialLines = Drain(session, "tab2", 100);

                // Toggling ShowWsl on Linux must not flip already-running tabs.
                vm.ShowWsl = true;
                Settle(window);
                var p0AfterShowOn = window.TerminalPaneModels[0]!.OwnsSize;
                var p1AfterShowOn = window.TerminalPaneModels[1]!.OwnsSize;
                var p0AfterShowOnLines = Drain(session, "tab1", 100);
                var p1AfterShowOnLines = Drain(session, "tab2", 100);

                vm.ShowWsl = false;
                Settle(window);
                var p0AfterShowOff = window.TerminalPaneModels[0]!.OwnsSize;
                var p1AfterShowOff = window.TerminalPaneModels[1]!.OwnsSize;
                var p1AfterShowOffLines = Drain(session, "tab2", 100);

                // Restarting each tab into the opposite mode updates Track and flips OwnsSize accordingly.
                vm.Tabs[0].Track = new TabTrack(session.Directory + "/tab-lib.sh", session.Directory, "tab3", Headless: false);
                vm.Tabs[1].Track = new TabTrack(session.Directory + "/tab-lib.sh", session.Directory, "tab4", Headless: true);
                Settle(window);
                var p0AfterRestart = window.TerminalPaneModels[0]!.OwnsSize;
                var p1AfterRestart = window.TerminalPaneModels[1]!.OwnsSize;
                var p0RestartedLines = Drain(session, "tab3", 100);
                var p1RestartedSizes = Drain(session, "tab4", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();

                return (p0InitialOwns, p1InitialOwns, p0InitialSizes, p1InitialLines,
                    p0AfterShowOn, p1AfterShowOn, p0AfterShowOnLines, p1AfterShowOnLines,
                    p0AfterShowOff, p1AfterShowOff, p1AfterShowOffLines,
                    p0AfterRestart, p1AfterRestart, p0RestartedLines, p1RestartedSizes);
            }
            finally { window.Close(); }
        });

        Assert.True(r.p0InitialOwns);
        Assert.False(r.p1InitialOwns);
        Assert.Single(r.p0InitialSizes);
        Assert.DoesNotContain(r.p1InitialLines, l => l.StartsWith("size ", StringComparison.Ordinal));

        Assert.True(r.p0AfterShowOn);
        Assert.False(r.p1AfterShowOn);
        Assert.DoesNotContain("size release", r.p0AfterShowOnLines);
        Assert.DoesNotContain(r.p1AfterShowOnLines, l => l.StartsWith("size ", StringComparison.Ordinal));

        Assert.True(r.p0AfterShowOff);
        Assert.False(r.p1AfterShowOff);
        Assert.DoesNotContain(r.p1AfterShowOffLines, l => l.StartsWith("size ", StringComparison.Ordinal));

        Assert.False(r.p0AfterRestart);
        Assert.True(r.p1AfterRestart);
        Assert.DoesNotContain(r.p0RestartedLines, IsSize);
        Assert.Single(r.p1RestartedSizes);
    }

    [Fact]
    public void OnWindowsOnlyWindowedPanesReleaseSizeWhenShowWslTurnsOn()
    {
        static bool IsSize(string line) => line.StartsWith("size ", StringComparison.Ordinal) && line != "size release";

        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            vm.Tabs[0].Track = vm.Tabs[0].Track! with { Headless = true };
            vm.Tabs[1].Track = vm.Tabs[1].Track! with { Headless = false };
            var window = new MainWindow(vm) { Width = 1440, Height = 820, IsWindowsTerminalPlatform = () => true };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initial = (window.TerminalPaneModels[0]!.OwnsSize, window.TerminalPaneModels[1]!.OwnsSize);
                var s0 = Drain(session, "tab1", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();
                var s1 = Drain(session, "tab2", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();

                vm.ShowWsl = true;
                Settle(window);
                var afterShowOn = (window.TerminalPaneModels[0]!.OwnsSize, window.TerminalPaneModels[1]!.OwnsSize);
                var r0 = Drain(session, "tab1", 0, _ => true);
                var r1 = Drain(session, "tab2", 0, Released);

                vm.ShowWsl = false;
                Settle(window);
                var afterShowOff = (window.TerminalPaneModels[0]!.OwnsSize, window.TerminalPaneModels[1]!.OwnsSize);
                var s0Again = Drain(session, "tab1", 0, _ => true).Where(IsSize).ToList();
                var s1Again = Drain(session, "tab2", 0, lines => lines.Any(IsSize)).Where(IsSize).ToList();
                return (initial, s0, s1, afterShowOn, r0, r1, afterShowOff, s0Again, s1Again);
            }
            finally { window.Close(); }
        });

        Assert.Equal((true, true), r.initial);
        Assert.Single(r.s0);
        Assert.Single(r.s1);
        Assert.Equal((true, false), r.afterShowOn);
        Assert.DoesNotContain("size release", r.r0);
        Assert.Contains("size release", r.r1);
        Assert.Equal((true, true), r.afterShowOff);
        Assert.Empty(r.s0Again);
        Assert.Single(r.s1Again);
    }

    [Fact]
    public void QuestionNotificationInMultiPaneFocusesVisiblePaneOrSwitchesActivePane()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var session = new TabSession(Path.Combine(_root, "q-sessions"), DateTime.Now);
            var vm = MakeSession(null, runningCount: 0, layout: TerminalLayout.SplitHId, hidden: false);
            vm.Notifications = true;
            foreach (var tab in vm.Tabs.Take(3))
            {
                tab.LaunchedAs = tab.ToConfig(forLaunch: true);
                tab.Session = session;
                tab.Track = session.NewTrack(statusChannel: true);
                tab.SetState(TabState.Running, null, activity: Activity.Idle);
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Question on Boreal (will be visible in pane 1).
            File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(vm.Tabs[1].TrackId!)),
                JsonSerializer.Serialize(new { v = 1, at = now + 100, kind = "question", id = "q1", text = "Pick env?", options = new[] { "dev", "prod" }, free = false }) + "\n");
            vm.UpdateChannel(vm.Tabs[1], session.ReadChannel(vm.Tabs[1].TrackId!));

            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                // Pane 0 = Atlas (focused), Pane 1 = Boreal. Notification click focuses Pane 1 and its question.
                window.OpenLatestQuestion();
                Settle(window);
                var view = window.TerminalViewControl;
                var visibleFocusedPane = view.FocusedPaneIndex;
                var visibleTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var inPane1Question = window.FocusManager?.GetFocusedElement() is Visual v1
                    && view.FindControl<QuestionPanelView>("Questions")!.IsVisualAncestorOf(v1);

                // Newer question on Cirrus (not currently visible in either pane) -> switches focused pane (1) to Cirrus and focuses its question.
                File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(vm.Tabs[2].TrackId!)),
                    JsonSerializer.Serialize(new { v = 1, at = now + 500, kind = "question", id = "q2", text = "Run deploy?", options = new[] { "yes", "no" }, free = false }) + "\n");
                vm.UpdateChannel(vm.Tabs[2], session.ReadChannel(vm.Tabs[2].TrackId!));
                window.OpenLatestQuestion();
                Settle(window);
                var switchedTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var inCirrusQuestion = window.FocusManager?.GetFocusedElement() is Visual v2
                    && view.FindControl<QuestionPanelView>("Questions")!.IsVisualAncestorOf(v2);

                return (visibleFocusedPane, visibleTabs, inPane1Question, switchedTabs, inCirrusQuestion);
            }
            finally { window.Close(); }
        });

        Assert.Equal(1, r.visibleFocusedPane);
        Assert.Equal(new string?[] { "Atlas", "Boreal" }, r.visibleTabs);
        Assert.True(r.inPane1Question);
        Assert.Equal(new string?[] { "Atlas", "Cirrus" }, r.switchedTabs);
        Assert.True(r.inCirrusQuestion);
    }

    [Fact]
    public void CompactPaneControlsSupportContextCommandAndAgentPick()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(null, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: false);
            var atlas = vm.Tabs[0];
            atlas.SetState(TabState.Running, null, activity: Activity.Busy);
            atlas.RefreshInputState(new TabLog(42, 1, true, null, false, Activity: Activity.Busy) { CliStartAt = 5, MirrorProtocol = TabMirror.Protocol }, DateTime.UtcNow);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(atlas, t => new TerminalViewModel(t, () => null));
                Settle(window);
                var pane = window.TerminalViewControl.PaneViews[0];
                var click = pane.ClickContext(ContextCommand.CompactKind);
                Settle(window);
                var queued = pane.AnswerContext(ContextCommand.Choice.WhenIdle);
                Settle(window);
                var waiting = atlas.PendingContext?.Kind;
                var cancel = pane.ClickContext(ContextCommand.CompactKind);
                Settle(window);

                var otherModel = atlas.Models.First(m => m != atlas.Model);
                var asked = 0;
                pane.OpenAgentMenu();
                Settle(window);
                var picker = window.OwnedWindows.OfType<AgentModelPickerWindow>().Single();
                picker.Model.Model = otherModel;
                picker.ConfirmForTest = (_, _) => { asked++; return Task.FromResult(new PickerRestartAnswer(RestartChoice.Later, null)); };
                Settle(window);
                var apply = picker.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Loc.Get("agentPicker.apply")));
                apply.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                return (click, queued, waiting, cancel, atlas.PendingContext, atlas.Model == otherModel, asked);
            }
            finally { window.Close(); }
        });

        Assert.Equal(TerminalViewModel.ContextClick.Ask, r.click);
        Assert.True(r.queued);
        Assert.Equal(ContextCommand.CompactKind, r.waiting);
        Assert.Equal(TerminalViewModel.ContextClick.Cancelled, r.cancel);
        Assert.Null(r.PendingContext);
        Assert.True(r.Item6);
        Assert.Equal(1, r.asked);
    }

    private static void MarkRunning(MainViewModel vm, TabSession session, params TabViewModel[] tabs)
    {
        for (var i = 0; i < tabs.Length; i++)
        {
            var t = tabs[i];
            t.LaunchedAs = t.ToConfig(forLaunch: true);
            t.Session = session;
            t.Track = session.Track("tab" + (i + 1));
            t.SetState(TabState.Running, null, activity: Activity.Idle);
        }
    }

    [Fact]
    public void MultiPaneRemembersPaneTabsAcrossCloseReopenAndRestartIncludingSubTabs()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "atlas-sub"), ("tab3", "boreal"), ("tab4", "cirrus"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs =
                [
                    new()
                    {
                        Id = "p-atlas", Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true,
                        SubTabs = [new() { Id = "p-atlas-sub", Name = "Atlas · 2", Llm = "codex", Enabled = true }],
                    },
                    new() { Id = "p-boreal", Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                    new() { Id = "p-cirrus", Name = "Cirrus", Directory = "/srv/cirrus", Llm = "claude", Enabled = true },
                ],
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());

            var atlas = vm.Tabs.Single(t => t.Id == "p-atlas");
            var sub = vm.Tabs.Single(t => t.Id == "p-atlas-sub");
            var boreal = vm.Tabs.Single(t => t.Id == "p-boreal");
            var cirrus = vm.Tabs.Single(t => t.Id == "p-cirrus");

            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            string[] savedAfterSwap;
            string?[] reopenedTabs;
            int reopenedFocus;
            try
            {
                window.OpenTerminalView(atlas);
                Settle(window);
                // Initial: [Atlas, Atlas · 2, Boreal, Cirrus]. Swap pane 0 with subtab -> [Atlas · 2, Atlas, Boreal, Cirrus].
                window.SwitchPaneTab(0, sub);
                Settle(window);
                // Swap pane 1 with Cirrus -> [Atlas · 2, Cirrus, Boreal, Atlas].
                window.SwitchPaneTab(1, cirrus);
                Settle(window);
                // Swap pane 2 with Atlas -> [Atlas · 2, Cirrus, Atlas, Boreal].
                window.SwitchPaneTab(2, atlas);
                Settle(window);
                savedAfterSwap = ConfigStore.Load().TerminalPaneTabs.ToArray();

                // Close and reopen by clicking Atlas (saved in pane 2) -> restores exact positions and focuses pane 2.
                window.CloseTerminalView();
                Settle(window);
                window.OpenTerminalView(atlas);
                Settle(window);
                reopenedTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                reopenedFocus = window.TerminalViewControl.FocusedPaneIndex;
            }
            finally { window.Close(); }

            // Simulate full BoosterAI restart: fresh MainViewModel + MainWindow loaded from config.json.
            var vm2 = new MainViewModel(ConfigStore.Load());
            vm2.ShowNotification = (_, _, _) => { };
            MarkRunning(vm2, session, vm2.Tabs.ToArray());
            var boreal2 = vm2.Tabs.Single(t => t.Id == "p-boreal");
            var window2 = new MainWindow(vm2) { Width = 1500, Height = 960 };
            window2.Show();
            try
            {
                window2.OpenTerminalView(boreal2);
                Settle(window2);
                var restartedTabs = window2.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var restartedFocus = window2.TerminalViewControl.FocusedPaneIndex;
                var restartedFocusedName = window2.TerminalViewTab?.Name;
                return (savedAfterSwap, reopenedTabs, reopenedFocus, restartedTabs, restartedFocus, restartedFocusedName);
            }
            finally { window2.Close(); }
        });

        Assert.Equal(["p-atlas-sub", "p-cirrus", "p-atlas", "p-boreal"], r.savedAfterSwap);
        Assert.Equal(new string?[] { "Atlas · 2", "Cirrus", "Atlas", "Boreal" }, r.reopenedTabs);
        Assert.Equal(2, r.reopenedFocus);
        Assert.Equal(new string?[] { "Atlas · 2", "Cirrus", "Atlas", "Boreal" }, r.restartedTabs);
        Assert.Equal(3, r.restartedFocus);
        Assert.Equal("Boreal", r.restartedFocusedName);
    }

    [Fact]
    public void ClickingUnsavedTabPlacesItInSlotZeroAndRestoresSavedRunningTabsWithoutDuplicates()
    {
        var session = FakeMirrors(("tab1", "a"), ("tab2", "b"), ("tab3", "c"), ("tab4", "d"), ("tab5", "e"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.SplitHId,
                Notifications = false,
                Tabs =
                [
                    new() { Id = "a", Name = "Atlas", Directory = "/srv/a", Llm = "claude", Enabled = true },
                    new() { Id = "b", Name = "Boreal", Directory = "/srv/b", Llm = "codex", Enabled = true },
                    new() { Id = "c", Name = "Cirrus", Directory = "/srv/c", Llm = "claude", Enabled = true },
                    new() { Id = "d", Name = "Delta", Directory = "/srv/d", Llm = "agy", Enabled = true },
                    new() { Id = "e", Name = "Echo", Directory = "/srv/e", Llm = "codex", Enabled = true },
                ],
                TerminalPaneTabs = ["d", "c"],
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());

            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                // Click Echo (not in saved ["d", "c"]) -> Echo at slot 0 (focused), Cirrus kept in slot 1.
                window.OpenTerminalView(vm.Tabs.Single(t => t.Id == "e"));
                Settle(window);
                var tabsWhenBothRun = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var focusWhenBothRun = window.TerminalViewControl.FocusedPaneIndex;

                // Reset saved to ["d", "c"], stop Cirrus, close and reopen by clicking Echo -> slot 0 = Echo, slot 1 = Delta.
                window.CloseTerminalView();
                vm.SetTerminalPaneTabs(["d", "c"]);
                vm.Tabs.Single(t => t.Id == "c").SetState(TabState.Closed, 0);
                window.OpenTerminalView(vm.Tabs.Single(t => t.Id == "e"));
                Settle(window);
                var tabsWhenSlot1Stopped = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                return (tabsWhenBothRun, focusWhenBothRun, tabsWhenSlot1Stopped);
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Echo", "Cirrus" }, r.tabsWhenBothRun);
        Assert.Equal(0, r.focusWhenBothRun);
        Assert.Equal(new string?[] { "Echo", "Delta" }, r.tabsWhenSlot1Stopped);
    }

    [Fact]
    public void MissingClosedAndRemovedSavedTabsAreSkippedGracefullyWithoutDuplicates()
    {
        var session = FakeMirrors(("tab1", "a"), ("tab2", "b"), ("tab3", "c"), ("tab4", "d"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs =
                [
                    new() { Id = "a", Name = "Atlas", Directory = "/srv/a", Llm = "claude", Enabled = true },
                    new() { Id = "b", Name = "Boreal", Directory = "/srv/b", Llm = "codex", Enabled = true },
                    new() { Id = "c", Name = "Cirrus", Directory = "/srv/c", Llm = "claude", Enabled = true },
                    new() { Id = "d", Name = "Delta", Directory = "/srv/d", Llm = "agy", Enabled = true },
                ],
                TerminalPaneTabs = ["d", "c", "b", "a"],
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            var atlas = vm.Tabs.Single(t => t.Id == "a");
            var boreal = vm.Tabs.Single(t => t.Id == "b");
            var cirrus = vm.Tabs.Single(t => t.Id == "c");
            var delta = vm.Tabs.Single(t => t.Id == "d");
            // Only Delta and Atlas are running; Cirrus is stopped (still configured), Boreal is removed.
            MarkRunning(vm, session, delta, atlas);
            vm.Tabs.Remove(boreal);

            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(atlas);
                Settle(window);
                var tabsWithGaps = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var focusWithGaps = window.TerminalViewControl.FocusedPaneIndex;
                var savedAfterGaps = ConfigStore.Load().TerminalPaneTabs.ToArray();

                // Cirrus starts again -> reopening puts Cirrus right back into its remembered slot 1.
                window.CloseTerminalView();
                cirrus.LaunchedAs = cirrus.ToConfig(forLaunch: true);
                cirrus.Session = session;
                cirrus.Track = session.Track("tab3");
                cirrus.SetState(TabState.Running, null, activity: Activity.Idle);
                window.OpenTerminalView(delta);
                Settle(window);
                var tabsAfterCirrusStarts = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                return (tabsWithGaps, focusWithGaps, savedAfterGaps, tabsAfterCirrusStarts);
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Delta", null, null, "Atlas" }, r.tabsWithGaps);
        Assert.Equal(3, r.focusWithGaps);
        // Configured non-running Cirrus stays remembered in slot 1, while removed Boreal is dropped from slot 2.
        Assert.Equal(["d", "c", "", "a"], r.savedAfterGaps);
        Assert.Equal(new string?[] { "Delta", "Cirrus", null, "Atlas" }, r.tabsAfterCirrusStarts);
    }

    [Fact]
    public void AutomaticShrinkAndOpenWhileShrunkPreserveSavedPaneTabsAndGrowRestoresExactSlots()
    {
        var session = FakeMirrors(("tab1", "a"), ("tab2", "b"), ("tab3", "c"), ("tab4", "d"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs =
                [
                    new() { Id = "a", Name = "Atlas", Directory = "/srv/a", Llm = "claude", Enabled = true },
                    new() { Id = "b", Name = "Boreal", Directory = "/srv/b", Llm = "codex", Enabled = true },
                    new() { Id = "c", Name = "Cirrus", Directory = "/srv/c", Llm = "claude", Enabled = true },
                    new() { Id = "d", Name = "Delta", Directory = "/srv/d", Llm = "agy", Enabled = true },
                ],
                TerminalPaneTabs = ["d", "c", "b", "a"],
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());

            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs.Single(t => t.Id == "b"));
                Settle(window);
                // Boreal is at slot 2 and focused. Shrink to split-h, then single.
                window.Width = 1440;
                window.Height = 700;
                Settle(window);
                var savedAtSplit = ConfigStore.Load().TerminalPaneTabs.ToArray();

                window.Width = 1100;
                window.Height = 560;
                Settle(window);
                var savedAtSingle = ConfigStore.Load().TerminalPaneTabs.ToArray();

                // Grow back -> exact saved slot order restored with Boreal still focused in pane 2.
                window.Width = 1500;
                window.Height = 960;
                Settle(window);
                var restoredTabs = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var restoredFocus = window.TerminalViewControl.FocusedPaneIndex;

                // Close, shrink window to split-h, and reopen while shrunk -> saved 4-pane order stays intact!
                window.CloseTerminalView();
                window.Width = 1440;
                window.Height = 700;
                Settle(window);
                window.OpenTerminalView(vm.Tabs.Single(t => t.Id == "b"));
                Settle(window);
                var savedAfterOpenShrunk = ConfigStore.Load().TerminalPaneTabs.ToArray();

                // Grow back to 1500x960 -> all 4 saved slots restored in exact order!
                window.Width = 1500;
                window.Height = 960;
                Settle(window);
                var grownAfterOpenShrunk = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();
                var grownFocus = window.TerminalViewControl.FocusedPaneIndex;

                return (savedAtSplit, savedAtSingle, restoredTabs, restoredFocus, savedAfterOpenShrunk, grownAfterOpenShrunk, grownFocus);
            }
            finally { window.Close(); }
        });

        Assert.Equal(["d", "c", "b", "a"], r.savedAtSplit);
        Assert.Equal(["d", "c", "b", "a"], r.savedAtSingle);
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.restoredTabs);
        Assert.Equal(2, r.restoredFocus);
        Assert.Equal(["d", "c", "b", "a"], r.savedAfterOpenShrunk);
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.grownAfterOpenShrunk);
        Assert.Equal(2, r.grownFocus);
    }

    [Fact]
    public void SwitchingToSinglePreservesSavedPaneTabsWhileExplicitMultiPaneLayoutChangeSaves()
    {
        var session = FakeMirrors(("tab1", "a"), ("tab2", "b"), ("tab3", "c"), ("tab4", "d"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs =
                [
                    new() { Id = "a", Name = "Atlas", Directory = "/srv/a", Llm = "claude", Enabled = true },
                    new() { Id = "b", Name = "Boreal", Directory = "/srv/b", Llm = "codex", Enabled = true },
                    new() { Id = "c", Name = "Cirrus", Directory = "/srv/c", Llm = "claude", Enabled = true },
                    new() { Id = "d", Name = "Delta", Directory = "/srv/d", Llm = "agy", Enabled = true },
                ],
                TerminalPaneTabs = ["d", "c", "b", "a"],
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());

            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs.Single(t => t.Id == "d"));
                Settle(window);

                // Switch to single -> preserves saved 4-pane arrangement.
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Settle(window);
                var savedInSingle = ConfigStore.Load().TerminalPaneTabs.ToArray();

                // Switch back to 2x2 -> restores all 4 panes in saved order.
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(window);
                var tabsBackInGrid = window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();

                // Explicitly switch to split-h -> updates saved list to the 2 active panes.
                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Settle(window);
                var savedInSplitH = ConfigStore.Load().TerminalPaneTabs.ToArray();

                return (savedInSingle, tabsBackInGrid, savedInSplitH);
            }
            finally { window.Close(); }
        });

        Assert.Equal(["d", "c", "b", "a"], r.savedInSingle);
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.tabsBackInGrid);
        Assert.Equal(["d", "c"], r.savedInSplitH);
    }

    private static bool CanRunRealTab => OperatingSystem.IsLinux() && File.Exists("/usr/bin/script") && OnPath("python3");
    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));

    private (TabSession Session, TabTrack Track, Process Process) StartCatOrChatterTab(TabSession session, bool chatter)
    {
        var track = session.NewTrack()!;
        var tab = new TabConfig { Llm = "codex", Directory = session.Directory };
        var script = chatter
            ? "import sys, time\ni = 0\nwhile True:\n    sys.stdout.write(f'chatter line {i:06d} ' + 'x'*50 + '\\r\\n')\n    sys.stdout.flush()\n    i += 1\n    time.sleep(0.02)\n"
            : null;
        string body;
        if (script is not null)
        {
            var py = Path.Combine(session.Directory, track.Id + "_chatter.py");
            File.WriteAllText(py, script);
            body = "codex() { python3 " + Launcher.Quote(py) + "\n}\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        }
        else
        {
            body = "codex() { cat\n}\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        }
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("stty rows 24 cols 80 && bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, _root);
        var process = Process.Start(psi)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return (session, track, process);
    }

    /// <summary>
    /// #385 parity with 4 active panes (#399): measures real key-to-echo latency on Linux using real bs_pty + cat for 1 pane
    /// vs 4 simultaneous active panes where the other 3 panes continuously produce output at 50 lines/sec, driven by one shared
    /// 10 ms typing-pace loop.
    /// </summary>
    [LinuxFact(LinuxOnly.Shell)]
    public void RealKeyToEchoLatencyStaysFastWithFourSimultaneousActivePanes()
    {
        if (!CanRunRealTab) return;
        var session = new TabSession(Path.Combine(_root, "lat-sessions"), DateTime.UtcNow);
        var procs = new List<Process>();
        try
        {
            var (_, catTrack, catProc) = StartCatOrChatterTab(session, chatter: false);
            procs.Add(catProc);
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(catTrack.Id) is not null, 30000));

            using var catView = new TerminalViewModel(null, () => session.Mirror(catTrack.Id));
            // Attach first (Look() opens the mirror on the first Poll), then warm up bs_pty fast poll.
            Assert.True(SpinWait.SpinUntil(() => { catView.Poll(); return catView.IsLive; }, 8000));
            var warmEnd = Environment.TickCount64 + 8000;
            catView.Send("W\r");
            while (Environment.TickCount64 < warmEnd && !catView.Emulator.ScreenText().Contains("W"))
            {
                catView.Poll();
                Thread.Sleep(10);
            }
            Assert.Contains("W", catView.Emulator.ScreenText());

            double MeasureMedian(IReadOnlyList<TerminalViewModel> allPanes, TerminalViewModel target, string prefix)
            {
                var samples = new List<double>();
                for (var i = 0; i < 9; i++)
                {
                    var marker = $"{prefix}{i}";
                    var start = Stopwatch.GetTimestamp();
                    target.Send(marker + "\r");
                    var deadline = Environment.TickCount64 + 5000;
                    var seen = false;
                    while (Environment.TickCount64 < deadline)
                    {
                        foreach (var p in allPanes) p.Poll();
                        if (target.Emulator.ScreenText().Contains(marker)) { seen = true; break; }
                        Thread.Sleep(10);
                    }
                    Assert.True(seen, $"Echo for {marker} timed out");
                    samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Thread.Sleep(25);
                }
                samples.Sort();
                return samples[samples.Count / 2];
            }

            var onePaneMs = MeasureMedian([catView], catView, "S");

            // Now start 3 noisy chatter panes producing continuous output simultaneously.
            var noisyViews = new List<TerminalViewModel>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var (_, t, p) = StartCatOrChatterTab(session, chatter: true);
                    procs.Add(p);
                    Assert.True(SpinWait.SpinUntil(() => session.Mirror(t.Id) is not null, 30000));
                    var v = new TerminalViewModel(null, () => session.Mirror(t.Id));
                    noisyViews.Add(v);
                }
                // Confirm all 3 noisy panes are actively streaming output.
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    foreach (var v in noisyViews) v.Poll();
                    return noisyViews.All(v => v.Emulator.ScreenText().Contains("chatter line"));
                }, 10000));

                var allFour = new List<TerminalViewModel> { catView };
                allFour.AddRange(noisyViews);
                var fourPaneMs = MeasureMedian(allFour, catView, "M");
                _output.WriteLine($"Key-to-echo median latency (real bs_pty + cat): 1 pane = {onePaneMs:F1} ms, 4 active panes (3 streaming) = {fourPaneMs:F1} ms");
                Assert.True(fourPaneMs < 150, $"Expected fast echo with 4 active panes, got {fourPaneMs:F1} ms");
            }
            finally
            {
                foreach (var v in noisyViews) v.Dispose();
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try
                {
                    if (!p.HasExited) p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                catch { }
                p.Dispose();
            }
        }
    }

    // #616: the pane drag handle, Flytta till and the swap of two panes.

    private static string?[] PaneNames(MainWindow window) => window.TerminalPaneModels.Select(m => m?.Tab?.Name).ToArray();

    /// <summary>Drags pane <paramref name="from"/> over <paramref name="to"/> and drops it: the view's drag path without the OS's drag loop.</summary>
    private static bool DragPane(MainWindow window, int from, int to)
    {
        var view = window.TerminalViewControl;
        if (!view.BeginPaneDrag(from)) return false;
        view.HoverPane(to);
        var dropped = view.DropOnPane(to);
        view.EndPaneDrag();
        Settle(window);
        return dropped;
    }

    [Theory]
    [InlineData(TerminalLayout.Grid2x2Id, 4, 0, 3)]
    [InlineData(TerminalLayout.Grid2x2Id, 4, 1, 2)]
    [InlineData(TerminalLayout.SplitHId, 2, 0, 1)]
    [InlineData(TerminalLayout.SplitVId, 2, 1, 0)]
    [InlineData(TerminalLayout.Stack4Id, 4, 3, 1)]
    [InlineData(TerminalLayout.ThreeId, 3, 0, 2)]
    public void DroppingAPaneOnAnotherSwapsThemKeepingTheSameModelsAndSavesTheOrder(string layout, int panes, int from, int to)
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 4, layout: layout, hidden: true);
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var before = window.TerminalPaneModels.ToArray();
                var namesBefore = PaneNames(window);
                var gripShown = view.PaneViews.All(p => p.GripControl.IsVisible);
                var dropped = DragPane(window, from, to);
                var after = window.TerminalPaneModels.ToArray();
                var expected = before.ToArray();
                (expected[from], expected[to]) = (expected[to], expected[from]);
                var sameModels = after.Zip(expected).All(p => ReferenceEquals(p.First, p.Second));
                var paneViewsFollow = view.PaneViews.Select(p => p.Model).Zip(after).All(p => ReferenceEquals(p.First, p.Second));
                var disposed = after.Any(m => m is null);
                var saved = ConfigStore.Load().TerminalPaneTabs.ToArray();
                var expectedIds = expected.Select(m => m?.Tab?.Id ?? "").ToArray();
                return (gripShown, dropped, sameModels, paneViewsFollow, namesBefore, PaneNames(window), saved, expectedIds, view.FocusedPaneIndex, view.PaneViews.Any(p => p.IsDropTargetShown || p.IsDragSource));
            }
            finally { window.Close(); }
        });

        Assert.True(r.gripShown);
        Assert.True(r.dropped);
        Assert.True(r.sameModels);
        Assert.True(r.paneViewsFollow);
        Assert.Equal(panes, r.Item5.Length);
        Assert.Equal(r.Item5.Length, r.Item6.Length);
        Assert.Equal(r.Item8, r.saved.Take(panes).ToArray());
        Assert.Equal(to, r.Item9);
        Assert.False(r.Item10);
    }

    [Fact]
    public void ASwapKeepsTheTabsRunningWithoutAnyRestartOrSizeReleaseAndOnePaneViewPerModel()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SplitHId, hidden: true);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                Drain(session, "tab1", 60, SizedToItsPane(window, "tab1"));
                Drain(session, "tab2", 60, SizedToItsPane(window, "tab2"));
                var states = vm.Tabs.Take(2).Select(t => t.IsRunning).ToArray();
                DragPane(window, 0, 1);
                var log1 = Drain(session, "tab1", 100);
                var log2 = Drain(session, "tab2", 100);
                var stillRunning = vm.Tabs.Take(2).Select(t => t.IsRunning).SequenceEqual(states);
                var models = window.TerminalPaneModels;
                // Each model shows in exactly one pane; the focused model (what receives typing) is the one now in the target pane.
                return (stillRunning, log1, log2, models.Select(m => m?.Tab?.Name).ToArray(), window.TerminalModel?.Tab?.Name, window.TerminalViewControl.PaneViews.Select(p => p.Model).Distinct().Count());
            }
            finally { window.Close(); }
        });

        Assert.True(r.stillRunning);
        // Only a pane that went away releases its size; a swap sends no restart and no release.
        Assert.DoesNotContain(r.log1, l => l.Contains("size release") || l.Contains("restart"));
        Assert.DoesNotContain(r.log2, l => l.Contains("size release") || l.Contains("restart"));
        Assert.Equal(new string?[] { "Boreal", "Atlas" }, r.Item4);
        Assert.Equal("Atlas", r.Item5);
        Assert.Equal(2, r.Item6);
    }

    [Fact]
    public void ADraggedPaneMovesToAnEmptyPaneAndAnEmptyPaneCanBeTheDraggedOne()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.Grid2x2Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var initial = PaneNames(window);
                DragPane(window, 0, 3); // a tab onto an empty pane
                var afterTabToEmpty = PaneNames(window);
                var emptyShown = window.TerminalViewControl.PaneViews[0].FindControl<StackPanel>("EmptyState")!.IsVisible;
                var savedA = ConfigStore.Load().TerminalPaneTabs.ToArray();
                DragPane(window, 2, 1); // an empty pane onto Boreal
                var afterEmptyOnTab = PaneNames(window);
                var savedB = ConfigStore.Load().TerminalPaneTabs.ToArray();
                var droppedOnSelf = DragPane(window, 1, 1);
                return (initial, afterTabToEmpty, emptyShown, savedA, afterEmptyOnTab, savedB, droppedOnSelf, PaneNames(window), vm.Tabs.Take(2).All(t => t.IsRunning), ids: vm.Tabs.Select(t => t.Id).ToArray());
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Atlas", "Boreal", null, null }, r.initial);
        Assert.Equal(new string?[] { null, "Boreal", null, "Atlas" }, r.afterTabToEmpty);
        Assert.True(r.emptyShown);
        Assert.Equal(r.ids[1], r.savedA[1]);
        Assert.Equal(r.ids[0], r.savedA[3]);
        Assert.NotEqual(r.ids[0], r.savedA[0]);
        Assert.Equal(new string?[] { null, null, "Boreal", "Atlas" }, r.afterEmptyOnTab);
        Assert.False(r.droppedOnSelf);
        Assert.Equal(r.afterEmptyOnTab, r.Item8);
        Assert.True(r.Item9);
    }

    [Fact]
    public void ASwappedOrderSurvivesRestartAndALayoutSwitchBackAndForth()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"), ("tab4", "delta"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs = new List<TabConfig>(new[] { "Atlas", "Boreal", "Cirrus", "Delta" }.Select(n => new TabConfig { Id = "q-" + n.ToLowerInvariant(), Name = n, Directory = "/srv/" + n.ToLowerInvariant(), Llm = "claude", Enabled = true })),
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            string?[] afterSwitch, backAgain;
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                DragPane(window, 0, 3); // [Delta, Boreal, Cirrus, Atlas]
                DragPane(window, 1, 2); // [Delta, Cirrus, Boreal, Atlas]
                window.SetTerminalLayout(TerminalLayout.Grid3x2Id);
                Settle(window);
                afterSwitch = PaneNames(window);
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(window);
                backAgain = PaneNames(window);
            }
            finally { window.Close(); }
            var saved = ConfigStore.Load().TerminalPaneTabs.ToArray();

            var vm2 = new MainViewModel(ConfigStore.Load());
            vm2.ShowNotification = (_, _, _) => { };
            MarkRunning(vm2, session, vm2.Tabs.ToArray());
            var window2 = new MainWindow(vm2) { Width = 1500, Height = 960 };
            window2.Show();
            try
            {
                window2.OpenTerminalView(vm2.Tabs[0]);
                Settle(window2);
                return (afterSwitch, backAgain, saved, PaneNames(window2));
            }
            finally { window2.Close(); }
        });

        // Picking another layout keeps the swapped order (the view may adapt it to the window, here back to the 4 slots that fit).
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.afterSwitch.Take(4).ToArray());
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.backAgain);
        Assert.Equal(["q-delta", "q-cirrus", "q-boreal", "q-atlas"], r.saved);
        Assert.Equal(new string?[] { "Delta", "Cirrus", "Boreal", "Atlas" }, r.Item4);
    }

    /// <summary>
    /// #709: a layout change shows a hidden running tab instead of a stopped one. 2x2 shows Atlas, Boreal, Cirrus and Delta while Echo
    /// runs hidden; Delta stops. 3x2 gives Echo an empty pane and keeps Delta; back in 2x2, Echo takes Delta's pane. The placement is
    /// saved, and switching back and forth again gives the same panes.
    /// </summary>
    [Fact]
    public void ALayoutChangeShowsAHiddenRunningTabInsteadOfAStoppedOneAndSavesIt()
    {
        var session = FakeMirrors(("tab1", "a"), ("tab2", "b"), ("tab3", "c"), ("tab4", "d"), ("tab5", "e"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var cfg = new AppConfig
            {
                ShowWsl = true,
                TerminalLayout = TerminalLayout.Grid2x2Id,
                Notifications = false,
                Tabs = new List<TabConfig>(new[] { "Atlas", "Boreal", "Cirrus", "Delta", "Echo" }.Select(n => new TabConfig { Id = "h-" + n.ToLowerInvariant(), Name = n, Directory = "/srv/" + n.ToLowerInvariant(), Llm = "claude", Enabled = true })),
            };
            ConfigStore.Save(cfg);
            var vm = new MainViewModel(ConfigStore.Load());
            vm.ShowNotification = (_, _, _) => { };
            MarkRunning(vm, session, vm.Tabs.ToArray());
            var window = new MainWindow(vm) { Width = 2600, Height = 1100 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var opened = PaneNames(window);
                vm.Tabs.Single(t => t.Name == "Delta").SetState(TabState.Closed, 0);
                Settle(window);
                window.SetTerminalLayout(TerminalLayout.Grid3x2Id);
                Settle(window);
                var six = (window.EffectiveTerminalLayout.Id, PaneNames(window));
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(window);
                var four = PaneNames(window);
                var saved = ConfigStore.Load().TerminalPaneTabs.ToArray();
                window.SetTerminalLayout(TerminalLayout.Grid3x2Id);
                Settle(window);
                var sixAgain = PaneNames(window);
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                Settle(window);
                return (opened, six, four, saved, sixAgain, fourAgain: PaneNames(window), focus: window.TerminalViewTab?.Name);
            }
            finally { window.Close(); }
        });

        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta" }, r.opened);
        Assert.Equal(TerminalLayout.Grid3x2Id, r.six.Id);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Delta", "Echo", null }, r.six.Item2);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Echo" }, r.four);
        Assert.Equal(["h-atlas", "h-boreal", "h-cirrus", "h-echo"], r.saved);
        Assert.Equal(new string?[] { "Atlas", "Boreal", "Cirrus", "Echo", null, null }, r.sixAgain);
        Assert.Equal(r.four, r.fourAgain);
        Assert.Equal("Atlas", r.focus);
    }

    [Fact]
    public void FlyttaTillInThePaneMenuAndAltArrowsOnTheHandleSwapPanesFromTheKeyboard()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 3, layout: TerminalLayout.Grid2x2Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var pane = view.PaneViews[0];
                var flyout = (MenuFlyout)pane.FindControl<Button>("MoreButton")!.Flyout!;
                pane.OpenMoreMenu();
                Settle(window);
                var move = pane.MoveMenuItem;
                var header = move.Header as string;
                var entries = move.Items.OfType<MenuItem>().Select(i => i.Header as string).ToArray();
                move.Items.OfType<MenuItem>().First(i => (i.Header as string)!.Contains("Cirrus")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Settle(window);
                var afterMenu = PaneNames(window);
                flyout.Hide();
                // Alt+Right on the moved pane's handle moves it one pane on; at the edge nothing happens.
                var grip = view.PaneViews[2].GripControl;
                grip.Focus();
                window.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                Settle(window);
                var afterKey = PaneNames(window);
                view.PaneViews[3].GripControl.Focus();
                window.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                Settle(window);
                return (header, entries, afterMenu, afterKey, PaneNames(window), move.IsVisible);
            }
            finally { window.Close(); }
        });

        Assert.Equal("Flytta till", r.header);
        Assert.Equal(3, r.entries.Length);
        Assert.Contains("Ruta 2: Boreal", r.entries);
        Assert.Contains("Ruta 3: Cirrus", r.entries);
        Assert.Equal(new string?[] { "Cirrus", "Boreal", "Atlas", null }, r.afterMenu);
        Assert.Equal(new string?[] { "Cirrus", "Boreal", null, "Atlas" }, r.afterKey);
        Assert.Equal(r.afterKey, r.Item5);
    }

    [Fact]
    public void ClickingThePaneHandleKeepsKeyboardFocusOnItSoAltArrowsMoveThePane()
    {
        // #631: the pane's tunnel pointer handler must not post FocusTerminal for a click on the handle.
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
                var view = window.TerminalViewControl;
                var pane = view.PaneViews[1];
                var grip = pane.GripControl;
                var before = PaneNames(window);
                var at = grip.TranslatePoint(new(grip.Bounds.Width / 2, grip.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                var focused = (grip.IsFocused, pane.FindControl<TerminalCanvas>("Canvas")!.IsKeyboardFocusWithin, view.FocusedPaneIndex);
                window.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                Settle(window);
                return (focused, before, PaneNames(window), view.PaneViews.Any(p => p.IsDragSource || p.IsDropTargetShown));
            }
            finally { window.Close(); }
        });

        Assert.True(r.focused.Item1);
        Assert.False(r.focused.Item2);
        Assert.Equal(1, r.focused.Item3);
        Assert.Equal(new[] { r.before[0], r.before[2], r.before[1], r.before[3] }, r.Item3);
        Assert.False(r.Item4);
    }

    [Fact]
    public void CancellingADragLeavesTheOrderAndEveryPaneUntouchedAndTheTargetIsHighlightedWhileDragging()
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
                var view = window.TerminalViewControl;
                var before = PaneNames(window);
                var savedBefore = ConfigStore.Load().TerminalPaneTabs.ToArray();
                Assert.True(view.BeginPaneDrag(0));
                var secondDrag = view.BeginPaneDrag(1);
                var overOther = view.HoverPane(2);
                var shown = view.PaneViews.Select(p => p.IsDropTargetShown).ToArray();
                var sources = view.PaneViews.Select(p => p.IsDragSource).ToArray();
                var overSelf = view.HoverPane(0);
                var shownOnSelf = view.PaneViews.Any(p => p.IsDropTargetShown);
                view.HoverPane(1);
                var droppedAfterLeaving = false;
                view.HoverPane(null); // the pointer left every pane: a drop there does nothing
                // Esc / a drop outside ends the drag without a drop.
                view.EndPaneDrag();
                droppedAfterLeaving = view.DropOnPane(1);
                Settle(window);
                return (before, secondDrag, overOther, shown, sources, overSelf, shownOnSelf, droppedAfterLeaving, PaneNames(window), ConfigStore.Load().TerminalPaneTabs.ToArray(), savedBefore,
                    view.PaneViews.Any(p => p.IsDropTargetShown || p.IsDragSource), window.TerminalPaneModels.All(m => m is not null));
            }
            finally { window.Close(); }
        });

        Assert.False(r.secondDrag);
        Assert.True(r.overOther);
        Assert.Equal([false, false, true, false], r.shown);
        Assert.Equal([true, false, false, false], r.sources);
        Assert.False(r.overSelf);
        Assert.False(r.shownOnSelf);
        Assert.False(r.droppedAfterLeaving);
        Assert.Equal(r.before, r.Item9);
        Assert.Equal(r.savedBefore, r.Item10);
        Assert.False(r.Item12);
        Assert.True(r.Item13);
    }

    [Fact]
    public void TheHandleAndFlyttaTillExistOnlyInMultiPaneLayouts()
    {
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 2, layout: TerminalLayout.SingleId, hidden: true);
            var window = new MainWindow(vm) { Width = 1440, Height = 820 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                var single = (view.PaneViews[0].GripControl.IsVisible, view.PaneViews[0].MoveMenuItem.IsVisible, view.BeginPaneDrag(0), window.SwapPanes(0, 1),
                    view.PaneViews[0].TitleColorControl.IsVisible);
                return single;
            }
            finally { window.Close(); }
        });

        Assert.False(r.Item1);
        Assert.False(r.Item2);
        Assert.False(r.Item3);
        Assert.False(r.Item4);
        // #649: without the handle the tab's colour stays as the stripe.
        Assert.True(r.Item5);
    }

    [Fact]
    public void InMultiPaneLayoutsTheHandleCarriesTheTabColourInsteadOfTheStripeAndKeepsHoverAndFocusRings()
    {
        // #649: a pane showing a tab fills its handle with the tab's colour (dots by contrast) and hides the stripe; an empty pane's
        // handle stays plain; hover and keyboard focus still show their rings around the colour.
        var session = FakeMirrors(("tab1", "atlas"), ("tab2", "boreal"), ("tab3", "cirrus"));
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = MakeSession(session, runningCount: 3, layout: TerminalLayout.Grid2x2Id, hidden: true);
            var window = new MainWindow(vm) { Width = 1500, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var view = window.TerminalViewControl;
                static Avalonia.Media.Color? ColorOf(Avalonia.Media.IBrush? b) => (b as Avalonia.Media.ISolidColorBrush)?.Color;
                var panes = view.PaneViews.Select(p => (
                    tab: p.Model?.Tab,
                    grip: p.GripControl.IsVisible,
                    stripe: p.TitleColorControl.IsVisible,
                    fill: ColorOf(p.GripFillControl.Background),
                    colored: p.GripControl.Classes.Contains("colored"),
                    light: p.GripControl.Classes.Contains("light-dots"))).ToArray();
                var expected = panes.Select(p => p.tab is null ? (Avalonia.Media.Color?)null : ColorOf(p.tab.GroupColorBrush)).ToArray();
                Avalonia.Media.Color Res(string key) =>
                    ((Avalonia.Media.ISolidColorBrush)Application.Current!.FindResource(window.ActualThemeVariant, key)!).Color;
                var grip = view.PaneViews[1].GripControl;
                var rest = ColorOf(grip.BorderBrush);
                window.MouseMove(grip.TranslatePoint(new(grip.Bounds.Width / 2, grip.Bounds.Height / 2), window)!.Value);
                Settle(window);
                var hover = ColorOf(grip.BorderBrush);
                window.MouseMove(new(5, 5));
                grip.Focus(NavigationMethod.Tab);
                Settle(window);
                var focus = ColorOf(grip.BorderBrush);
                return (panes, expected, rest, hover, focus, faint: Res("FaintBrush"), link: Res("LinkBrush"));
            }
            finally { window.Close(); }
        });

        Assert.Equal(4, r.panes.Length);
        Assert.All(r.panes, p => Assert.True(p.grip));
        Assert.All(r.panes, p => Assert.False(p.stripe));
        var shown = r.panes.Select((p, i) => (p, i)).Where(x => x.p.tab is not null).ToArray();
        Assert.Equal(3, shown.Length);
        foreach (var (p, i) in shown)
        {
            Assert.True(p.colored);
            Assert.Equal(r.expected[i], p.fill);
            Assert.Equal(Converters.WantsLightGripDots(r.expected[i]!.Value), p.light);
        }
        var empty = r.panes.Single(p => p.tab is null);
        Assert.False(empty.colored);
        Assert.Equal((byte)0, empty.fill?.A ?? 0);
        Assert.Equal((byte)0, r.rest?.A);
        Assert.Equal(r.faint, r.hover);
        Assert.Equal(r.link, r.focus);
    }
}
