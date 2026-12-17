using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#222: the status dot's shape tells working, waiting and warning/error apart without colour alone.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class StatusDotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-statusdot-" + Guid.NewGuid().ToString("N"));

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public StatusDotTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private static TabViewModel Tab() =>
        new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] }).Tabs[0];

    public static TheoryData<string, StatusDotKind> States => new()
    {
        { "none", StatusDotKind.Plain },
        { "working", StatusDotKind.Working },
        { "busy", StatusDotKind.Working },
        { "idle", StatusDotKind.Idle },
        { "exited-ok", StatusDotKind.Idle },
        { "watching", StatusDotKind.Plain },
        { "starting", StatusDotKind.Plain },
        { "exited-error", StatusDotKind.Warn },
        { "missing", StatusDotKind.Warn },
        { "closed", StatusDotKind.Warn },
        { "waiting-restart", StatusDotKind.Plain },
    };

    [Theory]
    [MemberData(nameof(States))]
    public void EachStateHasItsShape(string state, StatusDotKind expected)
    {
        var tab = Tab();
        switch (state)
        {
            case "working": tab.SetState(TabState.Running, null, activity: Activity.Working); break;
            case "busy": tab.SetState(TabState.Running, null, activity: Activity.Busy); break;
            case "idle": tab.SetState(TabState.Running, null, activity: Activity.Idle); break;
            case "exited-ok": tab.SetState(TabState.CliExited, 0); break;
            case "watching": tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: 1); break;
            case "starting": tab.SetState(TabState.Starting, null); break;
            case "exited-error": tab.SetState(TabState.CliExited, 1); break;
            case "missing": tab.SetState(TabState.CliMissing, null); break;
            case "closed": tab.SetState(TabState.Closed, null); break;
            case "waiting-restart": tab.PendingRestart = true; tab.SetState(TabState.Running, null, activity: Activity.Busy); break;
        }
        Assert.Equal(expected, tab.StatusDot);
        // Exactly one shape is drawn: the filled dot (plain or working), the ring or the diamond.
        Assert.Equal(1, new[] { tab.StatusDotFilled, tab.StatusDotRing, tab.StatusDotDiamond }.Count(b => b));
        // Only a working tab has the arc (#308), and only its arc turns; every other shape stands still.
        Assert.Equal(expected == StatusDotKind.Working, tab.StatusSpinner);
        Assert.Equal(expected == StatusDotKind.Working && TabViewModel.SpinAnimates, tab.StatusSpins);
        Assert.Equal(expected == StatusDotKind.Working ? DotSpin.DotSize : 9, tab.StatusDotSize);
    }

    [Fact]
    public void TheDotFollowsTheStateAndRaisesItsShapes()
    {
        var tab = Tab();
        var raised = new List<string?>();
        tab.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        tab.SetState(TabState.Running, null, activity: Activity.Working);
        Assert.Equal(StatusDotKind.Working, tab.StatusDot);
        raised.Clear();
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(StatusDotKind.Idle, tab.StatusDot);
        Assert.Contains(nameof(TabViewModel.StatusDot), raised);
        Assert.Contains(nameof(TabViewModel.StatusSpins), raised);
        Assert.Contains(nameof(TabViewModel.StatusSpinner), raised);
        Assert.Contains(nameof(TabViewModel.StatusDotRing), raised);
    }

    /// <summary>
    /// #308: the working arc's style really turns, and each CPU level has its own pace: the axaml style's period equals DotSpin's
    /// for that level, it turns a full circle, and the measured angular speed matches that period.
    /// </summary>
    [Theory]
    [InlineData(CpuLevel.Low)]
    [InlineData(CpuLevel.Medium)]
    [InlineData(CpuLevel.High)]
    public void EachLevelTurnsAtItsOwnPace(CpuLevel level)
    {
        var expected = DotSpin.For(level);
        var cls = level.ToString().ToLowerInvariant();
        var (samples, style) = UiSession.Run(() =>
        {
            var arc = new Avalonia.Controls.Shapes.Path { Data = expected.Arc, Stroke = Avalonia.Media.Brushes.Green, RenderTransform = new Avalonia.Media.RotateTransform() };
            arc.Classes.AddRange(["status-spin", "spin", cls]);
            var window = new Avalonia.Controls.Window { Content = arc, Width = 50, Height = 50 };
            window.Show();
            try
            {
                // The headless animation clock follows real time: watch the arc for a moment.
                var seen = new List<(double Ms, double Angle)>();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 400)
                {
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    seen.Add((clock.Elapsed.TotalMilliseconds, ((Avalonia.Media.RotateTransform)arc.RenderTransform!).Angle));
                    Thread.Sleep(10);
                }
                return (seen, SpinStyle(Avalonia.Application.Current!.Styles, $"Path.status-spin.spin.{cls}"));
            }
            finally { window.Close(); }
        });
        Assert.NotNull(style);
        Assert.Equal(expected.Seconds, style.Value.Seconds, 3);
        Assert.Equal(0, style.Value.Start, 3);
        Assert.Equal(360, style.Value.End, 3);
        // The angle grows at 360° per period: compare the angle travelled (unwrapping the turn at 360°) with the time it took.
        var moved = samples.Skip(1).Select((s, i) => s.Angle - samples[i].Angle).Select(d => d < -180 ? d + 360 : d).ToList();
        Assert.True(moved.Count(d => d > 0) >= moved.Count / 2, string.Join(", ", samples));
        Assert.All(moved, d => Assert.True(d >= -0.001, string.Join(", ", samples)));
        var elapsed = samples[^1].Ms - samples.First(s => s.Angle > 0).Ms;
        var speed = moved.SkipWhile(d => d <= 0).Skip(1).Sum() / elapsed * 1000;
        Assert.InRange(speed, 360 / expected.Seconds * 0.6, 360 / expected.Seconds * 1.4);
    }

    /// <summary>The duration and the first and last key frames' angle of the named arc style.</summary>
    private static (double Seconds, double Start, double End)? SpinStyle(Avalonia.Styling.Styles styles, string selector)
    {
        foreach (var item in styles)
        {
            var found = item switch
            {
                Avalonia.Styling.Styles nested => SpinStyle(nested, selector),
                Avalonia.Markup.Xaml.Styling.StyleInclude { Loaded: Avalonia.Styling.Styles loaded } => SpinStyle(loaded, selector),
                Avalonia.Styling.Style style when style.Selector?.ToString() == selector
                    && style.Animations.OfType<Avalonia.Animation.Animation>().FirstOrDefault() is { } a => (a.Duration.TotalSeconds,
                        Value(a.Children[0], Avalonia.Media.RotateTransform.AngleProperty), Value(a.Children[^1], Avalonia.Media.RotateTransform.AngleProperty)),
                _ => ((double, double, double)?)null,
            };
            if (found is not null) return found;
        }
        return null;

        static double Value(Avalonia.Animation.KeyFrame frame, Avalonia.AvaloniaProperty property) =>
            Convert.ToDouble(frame.Setters.OfType<Avalonia.Styling.Setter>().Single(s => s.Property == property).Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void TheLevelsAreClearlyApart()
    {
        DotSpin[] levels = [DotSpin.Low, DotSpin.Medium, DotSpin.High];
        // Each step up turns clearly faster and has a clearly longer arc, by a margin one sees at a glance; the still arc
        // (animations off) shows the level by that length alone.
        foreach (var (lower, higher) in levels.Zip(levels.Skip(1)))
        {
            Assert.True(higher.Seconds <= lower.Seconds * 0.65, $"{lower} {higher}");
            Assert.True(higher.Sweep >= lower.Sweep + 60, $"{lower} {higher}");
        }
        Assert.Equal(DotSpin.Medium, DotSpin.For(CpuLevel.Medium));
        // Even Low turns visibly: at least 90° a second.
        Assert.True(360 / DotSpin.Low.Seconds >= 90);
    }

    /// <summary>
    /// The still arc starts at twelve o'clock and runs clockwise for its sweep, inside the 16 px box with room for its 2 px stroke,
    /// and leaves a gap around the smaller working dot.
    /// </summary>
    [Theory]
    [InlineData(CpuLevel.Low, 8, 1.5, 14.5, 8)]
    [InlineData(CpuLevel.Medium, 8, 1.5, 14.5, 14.5)]
    [InlineData(CpuLevel.High, 1.5, 1.5, 14.5, 14.5)]
    public void TheStillArcShowsTheLevelByItsLength(CpuLevel level, double left, double top, double right, double bottom)
    {
        var bounds = UiSession.Run(() => DotSpin.For(level).Arc.Bounds);
        Assert.Equal(left, bounds.Left, 1);
        Assert.Equal(top, bounds.Top, 1);
        Assert.Equal(right, bounds.Right, 1);
        Assert.Equal(bottom, bounds.Bottom, 1);
        Assert.True(DotSpin.Radius + 1 <= 8, "the stroke fits the 16 px box");
        Assert.True(DotSpin.Radius - 1 - DotSpin.DotSize / 2 >= 1.5, "a clear gap between the dot and the arc");
    }

    /// <summary>
    /// #308: rendered, a working dot moves and every other shape is perfectly still: two frames 300 ms apart differ only for the
    /// working states (at each CPU level), never for idle, waiting, watching, starting, failed or closed.
    /// </summary>
    [Theory]
    [InlineData("working-low", true)]
    [InlineData("working-medium", true)]
    [InlineData("working-high", true)]
    [InlineData("busy", true)]
    [InlineData("idle", false)]
    [InlineData("watching", false)]
    [InlineData("starting", false)]
    [InlineData("exited-error", false)]
    [InlineData("closed", false)]
    [InlineData("waiting-restart", false)]
    public void OnlyAWorkingDotMoves(string state, bool moves)
    {
        var (first, second) = UiSession.Run<(byte[], byte[])>(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            var tab = Tab();
            switch (state)
            {
                case "working-low": tab.SetCpuLevel(CpuLevel.Low, 0.15); tab.SetState(TabState.Running, null, activity: Activity.Working); break;
                case "working-medium": tab.SetCpuLevel(CpuLevel.Medium, 0.9); tab.SetState(TabState.Running, null, activity: Activity.Working); break;
                case "working-high": tab.SetCpuLevel(CpuLevel.High, 2.8); tab.SetState(TabState.Running, null, activity: Activity.Working); break;
                case "busy": tab.SetState(TabState.Running, null, activity: Activity.Busy); break;
                case "idle": tab.SetCpuLevel(CpuLevel.High, 2.8); tab.SetState(TabState.Running, null, activity: Activity.Idle); break;
                case "watching": tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: 1); break;
                case "starting": tab.SetState(TabState.Starting, null); break;
                case "exited-error": tab.SetState(TabState.CliExited, 1); break;
                case "closed": tab.SetState(TabState.Closed, null); break;
                case "waiting-restart": tab.SetState(TabState.Running, null, activity: Activity.Busy); tab.PendingRestart = true; break;
            }
            var window = new Avalonia.Controls.Window { Content = new StatusDotView { DataContext = tab }, Width = 40, Height = 40 };
            window.Show();
            try
            {
                byte[] Frame()
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    using var png = new MemoryStream();
                    Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)!.Save(png);
                    return png.ToArray();
                }
                var a = Frame();
                Thread.Sleep(300);
                return (a, Frame());
            }
            finally { window.Close(); TabViewModel.SpinAnimatesOverride = null; }
        });
        Assert.Equal(moves, !first.AsSpan().SequenceEqual(second));
    }

    /// <summary>
    /// #308: a row's dot exists long before its tab works. When the tab starts working, and again when its level changes, the arc
    /// takes its class and starts turning at the new pace; when the tab goes idle it stops and disappears.
    /// </summary>
    [Fact]
    public void TheArcStartsTurningWhenTheTabStartsWorking()
    {
        var log = UiSession.Run(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            var tab = Tab();
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            var view = new StatusDotView { DataContext = tab };
            var window = new Avalonia.Controls.Window { Content = view, Width = 40, Height = 40 };
            window.Show();
            var arc = view.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First(p => p.Classes.Contains("status-spin"));
            double Angle() => ((Avalonia.Media.RotateTransform)arc.RenderTransform!).Angle;
            // Headless, a render pass that changes nothing else stalls the animation clock (no steady frames as on a real
            // screen); invalidating the window each frame keeps the passes coming, as the screenshot's --anim-time does.
            // The spin follows the wall clock, and a slow runner (macOS CI, #618) overruns the window, so the turn is
            // summed step by step (each step far below 180°, no wrap ambiguity) and given as a rate in degrees a second.
            (double From, double To, bool Visible, double DegreesPerSecond) Watch(int ms)
            {
                // The first pass may (re)start the animation from another angle, so the measurement starts after it.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var from = Angle();
                var previous = from;
                var turned = 0.0;
                System.Diagnostics.Stopwatch? measured = null;
                while (clock.ElapsedMilliseconds < ms)
                {
                    window.InvalidateVisual();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(10);
                    var now = Angle();
                    if (measured is null) measured = System.Diagnostics.Stopwatch.StartNew();
                    else turned += (now - previous + 360) % 360;
                    previous = now;
                }
                var seconds = measured?.Elapsed.TotalSeconds ?? 0;
                return (from, previous, arc.IsEffectivelyVisible, seconds > 0 ? turned / seconds : 0);
            }
            try
            {
                var idle = Watch(150);
                tab.SetCpuLevel(CpuLevel.Low, 0.2);
                tab.SetState(TabState.Running, null, activity: Activity.Working);
                var low = Watch(300);
                tab.SetCpuLevel(CpuLevel.High, 2.5);
                var high = Watch(300);
                var highData = arc.Data;
                tab.SetState(TabState.Running, null, activity: Activity.Idle);
                var stopped = Watch(150);
                return (idle, low, high, highData, stopped);
            }
            finally { window.Close(); TabViewModel.SpinAnimatesOverride = null; }
        });
        Assert.False(log.idle.Visible);
        Assert.Equal(log.idle.From, log.idle.To);
        Assert.True(log.low.Visible);
        // Low turns about 130°/s and High about 450°/s on a steady clock. A loaded headless runner (macOS CI, #618) delivers
        // fewer animation frames, so the absolute bounds only prove that each turns; the ratio proves High is faster.
        Assert.InRange(log.low.DegreesPerSecond, 20, 270);
        Assert.True(log.high.Visible);
        Assert.InRange(log.high.DegreesPerSecond, 80, 730);
        Assert.True(log.high.DegreesPerSecond > log.low.DegreesPerSecond * 1.8);
        Assert.Same(DotSpin.High.Arc, log.highData);
        Assert.False(log.stopped.Visible);
    }

    /// <summary>
    /// #308: a tab that works close to its plan limit keeps #222's warning diamond, but inside the turning arc, so the warning
    /// never hides that it works; once it stops working only the diamond is left.
    /// </summary>
    [Fact]
    public void AWorkingTabNearItsLimitKeepsTheDiamondInsideTheArc()
    {
        var (working, idle) = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig
            {
                DefaultAccountNames = new() { ["claude"] = "Privat" },
                // Fable's own weekly window is in the warning range in the sample limits (the README screenshot's first row).
                Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude", Model = "claude-fable-5-2" }],
            });
            vm.ShowSampleStatus();
            vm.ShowSampleLimitsForAll();
            var tab = vm.Tabs[0];
            tab.SetCpuLevel(CpuLevel.Low, 0.2);
            tab.SetState(TabState.Running, null, activity: Activity.Working);
            var a = (tab.StatusIndicatorWarn, tab.StatusDot, tab.StatusSpinner, tab.StatusSpins, tab.StatusDiamondSize, tab.StatusDotDiamond);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            var b = (tab.StatusIndicatorWarn, tab.StatusDot, tab.StatusSpinner, tab.StatusSpins, tab.StatusDiamondSize, tab.StatusDotDiamond);
            return (a, b);
        });
        Assert.True(working.StatusIndicatorWarn, "the sample limits put the first claude account in the warning range");
        Assert.Equal(StatusDotKind.Warn, working.StatusDot);
        Assert.True(working.StatusDotDiamond);
        Assert.True(working.StatusSpinner);
        Assert.Equal(TabViewModel.SpinAnimates, working.StatusSpins);
        Assert.True(working.StatusDiamondSize <= DotSpin.DotSize + 1);
        Assert.Equal(StatusDotKind.Warn, idle.StatusDot);
        Assert.False(idle.StatusSpinner || idle.StatusSpins);
        Assert.Equal(10, idle.StatusDiamondSize);
    }

    /// <summary>#286: the working dot follows the CPU level, Medium without a reading; the other shapes and the accessible name stay.</summary>
    [Fact]
    public void TheWorkingDotShowsTheCpuLevel()
    {
        var tab = Tab();
        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        // A turn without a CPU reading: the default level, #222's pulse, and no load line in the popup.
        Assert.Equal(CpuLevel.Medium, tab.StatusLevel);
        Assert.True(tab.StatusLevelMedium);
        Assert.Equal(DotSpin.Medium, tab.StatusDotSpin);
        Assert.False(tab.HasPeekLoad);
        var name = tab.StatusActionName;
        var raised = new List<string?>();
        tab.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        tab.SetCpuLevel(CpuLevel.High, 2.34);
        Assert.Equal(CpuLevel.High, tab.StatusLevel);
        Assert.Equal([false, false, true], new[] { tab.StatusLevelLow, tab.StatusLevelMedium, tab.StatusLevelHigh });
        Assert.Equal(DotSpin.High, tab.StatusDotSpin);
        Assert.Same(DotSpin.High.Arc, tab.StatusArc);
        Assert.Contains(nameof(TabViewModel.StatusLevelHigh), raised);
        Assert.Contains(nameof(TabViewModel.StatusDotSpin), raised);
        Assert.Contains(nameof(TabViewModel.StatusArc), raised);
        Assert.Equal(StatusDotKind.Working, tab.StatusDot);
        Assert.Equal(name, tab.StatusActionName);
        Assert.True(tab.HasPeekLoad);
        Assert.Contains("234", tab.PeekLoad);
        tab.SetCpuLevel(CpuLevel.Low, 0.12);
        Assert.Equal(DotSpin.Low, tab.StatusDotSpin);
        // Waiting keeps its ring and has no load line, whatever the level.
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(StatusDotKind.Idle, tab.StatusDot);
        Assert.False(tab.StatusSpinner || tab.StatusSpins);
        Assert.False(tab.HasPeekLoad);
        // No reading (scan failed, tab stopped): back to the default.
        tab.SetCpuLevel(null, null);
        Assert.Equal(CpuLevel.Medium, tab.StatusLevel);
    }

    /// <summary>#227: the status column and the status popup draw the dot from the one shared control, so they never drift apart.</summary>
    [Theory]
    [InlineData("MainWindow.axaml")]
    [InlineData("StatusPeekView.axaml")]
    public void TheColumnAndThePopupShareTheDot(string file)
    {
        var src = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "BoosterAI");
        var xaml = File.ReadAllText(Path.Combine(src, file));
        Assert.Contains("<local:StatusDotView", xaml);
        Assert.DoesNotContain("{Binding StatusBrush}", xaml);
    }

    /// <summary>#322: the working arc takes the heavy resource's colour; both heavy resources split it; the tooltip names them.</summary>
    [Fact]
    public void ArcColourAndTooltipNameTheHeavyResources()
    {
        const long gib = 1L << 30;
        var tab = Tab();
        tab.SetState(TabState.Running, null, activity: Activity.Working);
        tab.SetCpuLevel(CpuLevel.Low, 0.15, gib);
        Assert.Equal(TabResources.None, tab.StatusResources);
        Assert.False(tab.StatusArcSplit);
        Assert.DoesNotContain("GB", tab.StatusTip);
        Assert.DoesNotContain("CPU", tab.PeekLoad);

        tab.SetCpuLevel(CpuLevel.Medium, 0.9, gib);
        Assert.Equal(TabResources.Cpu, tab.StatusResources);
        Assert.False(tab.StatusArcSplit);
        Assert.Contains("CPU 90", tab.StatusTip);
        // #333: one load line, the level and the resources; a medium level is never called heavy.
        Assert.Single(tab.PeekLoad.Split('\n'));
        Assert.DoesNotContain("Hög belastning", tab.StatusTip);
        Assert.DoesNotContain("Heavy", tab.StatusTip);
        Assert.Contains("90", tab.PeekLoad);
        Assert.Contains(Loc.Get("tabstate.level.medium"), tab.PeekLoad);

        tab.SetCpuLevel(CpuLevel.Low, 0.2, (long)(6.1 * gib), memoryHigh: true);
        Assert.Equal(TabResources.Memory, tab.StatusResources);
        Assert.Contains("6.1 GB", tab.StatusTip.Replace(',', '.'));
        Assert.DoesNotContain("CPU", tab.StatusTip.Split('\n')[^1]);
        Assert.Contains(Loc.Get("tabstate.level.low"), tab.PeekLoad);
        Assert.DoesNotContain("\n", tab.PeekLoad);

        tab.SetCpuLevel(CpuLevel.High, 2.8, (long)(6.1 * gib), memoryHigh: true);
        Assert.Equal(TabResources.Cpu | TabResources.Memory, tab.StatusResources);
        Assert.True(tab.StatusArcSplit);
        Assert.Contains(Loc.Get("tabstate.level.high"), tab.PeekLoad);
        Assert.Contains("280", tab.PeekLoad);
        Assert.Contains("GB", tab.PeekLoad);
        // The two halves together span the level's arc, so length and pace stay those of the highest level.
        Assert.NotSame(tab.StatusArc, tab.StatusArc2);
        Assert.Equal(DotSpin.High, tab.StatusDotSpin);

        // An idle tab shows no resource, whatever it holds in memory.
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(TabResources.None, tab.StatusResources);
    }

    /// <summary>#335: a GPU-heavy tab's arc takes the GPU colour as one more segment; the load line names the GPU and, on Windows, that the figure is all of WSL's.</summary>
    [Fact]
    public void GpuAddsASegmentAndALoadLinePart()
    {
        const long gib = 1L << 30;
        var tab = Tab();
        tab.SetState(TabState.Running, null, activity: Activity.Working);
        tab.SetCpuLevel(CpuLevel.Low, 0.12, gib, gpuShare: 0.78, gpuHigh: true, gpuWholeWsl: true);
        Assert.Equal(TabResources.Gpu, tab.StatusResources);
        Assert.False(tab.StatusArcSplit);
        Assert.Equal(["ResourceGpuBrush"], tab.ArcBrushKeys);
        Assert.Contains(Loc.Format("tabstate.resource.gpuWsl", 78), tab.PeekLoad);
        Assert.Contains(Loc.Get("tabstate.level.low"), tab.PeekLoad);
        Assert.DoesNotContain("CPU", tab.PeekLoad);

        tab.SetCpuLevel(CpuLevel.Medium, 0.9, gib, gpuShare: 0.6, gpuHigh: true);
        Assert.Equal(TabResources.Cpu | TabResources.Gpu, tab.StatusResources);
        Assert.True(tab.StatusArcSplit);
        Assert.False(tab.StatusArcThree);
        Assert.Equal(["ResourceCpuBrush", "ResourceGpuBrush"], tab.ArcBrushKeys);
        Assert.Same(tab.StatusDotSpin.Segment(0, 2), tab.StatusArc);
        Assert.EndsWith(Loc.Format("tabstate.resource.gpu", 60), tab.PeekLoad);

        tab.SetCpuLevel(CpuLevel.High, 2.4, (long)(5.3 * gib), memoryHigh: true, gpuShare: 0.91, gpuHigh: true, gpuWholeWsl: true);
        Assert.Equal(TabResources.Cpu | TabResources.Memory | TabResources.Gpu, tab.StatusResources);
        Assert.True(tab.StatusArcThree);
        Assert.Equal(["ResourceCpuBrush", "ResourceMemoryBrush", "ResourceGpuBrush"], tab.ArcBrushKeys);
        Assert.Same(DotSpin.High.Segment(2, 3), tab.StatusArc3);
        // The order is fixed: CPU, memory, GPU, so the GPU part ends the load line.
        Assert.EndsWith(Loc.Format("tabstate.resource.gpuWsl", 91), tab.PeekLoad);
        Assert.Contains("CPU 240", tab.PeekLoad);

        // Not heavy any more: no GPU colour or part.
        tab.SetCpuLevel(CpuLevel.Medium, 0.9, gib, gpuShare: 0.3, gpuHigh: false);
        Assert.DoesNotContain("GPU", tab.PeekLoad);
        Assert.False(tab.StatusArcSplit);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(TabResources.None, tab.StatusResources);
    }
}
