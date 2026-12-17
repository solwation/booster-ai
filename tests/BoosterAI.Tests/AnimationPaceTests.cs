using System.Text.RegularExpressions;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #623: BoosterAI drew a new frame up to 60 times a second while the window showed nothing that moved, from indeterminate progress
/// bars on hidden panels and from 60 frames/s style animations. Decorative animations now step together on one slow shared pace,
/// only while they can be seen, and no progress bar animates while its panel is hidden.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AnimationPaceTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bs-animpace-" + Guid.NewGuid().ToString("N"));

    public AnimationPaceTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(System.IO.Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private static string Src()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "BoosterAI.slnx"))) return System.IO.Path.Combine(dir.FullName, "src", "BoosterAI");
        throw new InvalidOperationException("Repository root not found.");
    }

    private static IEnumerable<string> Views() => Directory.EnumerateFiles(Src(), "*.axaml")
        .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}"));

    [Fact]
    public void NoProgressBarIsIndeterminateForGood()
    {
        // Avalonia keeps an indeterminate bar's animation running, and the window drawing, while a parent panel hides the bar.
        var offenders = Views().SelectMany(f => Regex.Matches(File.ReadAllText(f), @"<ProgressBar\b[^>]*IsIndeterminate=""True""")
            .Select(m => System.IO.Path.GetFileName(f))).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void TheDotsAndTheBoostHaveNoStyleAnimation()
    {
        var styles = File.ReadAllText(System.IO.Path.Combine(Src(), "Styles.axaml"));
        foreach (var selector in new[] { "Path.status-spin.spin", "local|BoostSparks.boost-sparks.spark", "local|BoostBolt.boost-bolt.spark", "Image.boost-icon.pulse" })
            Assert.DoesNotContain($"Selector=\"{selector}", styles);
    }

    [Fact]
    public void AnIdleMainWindowHasNoAnimatingProgressBar()
    {
        var animating = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] });
            var window = new MainWindow(vm) { Width = 1200, Height = 700 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                return window.GetLogicalDescendants().OfType<ProgressBar>().Where(p => p.IsIndeterminate).Select(p => p.Name ?? p.Width.ToString()).ToList();
            }
            finally { window.Close(); }
        });
        Assert.Empty(animating);
    }

    [Fact]
    public void AnIdleSettingsWindowHasNoAnimatingProgressBarOnAnyPage()
    {
        // #625: the Voice page's preparation bar was indeterminate while hidden whenever no preparation ran.
        var r = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }], CheckForUpdates = false });
            var window = new SettingsWindow(vm) { Width = 920, Height = 880 };
            window.Show();
            try
            {
                var animating = new List<string>();
                for (var page = 0; page < 6; page++)
                {
                    window.SelectedTabIndex = page;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    animating.AddRange(window.GetLogicalDescendants().OfType<ProgressBar>().Where(p => p.IsIndeterminate).Select(p => $"{page}:{p.Name}"));
                }
                return (animating, voiceBar: window.FindControl<ProgressBar>("VoicePreparationProgressBar") is not null);
            }
            finally { window.Close(); vm.Dispose(); }
        });
        Assert.True(r.voiceBar);
        Assert.Empty(r.animating);
    }

    [Fact]
    public void AnIdleInstallWizardHasNoAnimatingProgressBar()
    {
        var r = UiSession.Run(() =>
        {
            var vm = new InstallWizardViewModel(Installer.SamplePlan(), new AppConfig { WslDistro = "ExampleLinux" }, false, _ => { }) { Current = InstallWizardViewModel.Step.Install };
            var window = new InstallWizardWindow(vm);
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var bars = window.GetLogicalDescendants().OfType<ProgressBar>().ToList();
                return (vm.IsWorking, vm.IsVoiceIndeterminate, voiceBar: bars.Any(b => b.Name == "VoiceProgress"), animating: bars.Where(b => b.IsIndeterminate).Select(b => b.Name).ToList());
            }
            finally { window.Close(); }
        });
        Assert.False(r.IsWorking);
        Assert.False(r.IsVoiceIndeterminate);
        Assert.True(r.voiceBar);
        Assert.Empty(r.animating);
    }

    [Fact]
    public void TheTimerRunsFastOnlyWhileSomethingShows()
    {
        Assert.Null(AnimationPace.NextInterval(0, anyVisible: false));
        Assert.Equal(AnimationPace.Interval, AnimationPace.NextInterval(3, anyVisible: true));
        Assert.Equal(AnimationPace.IdleInterval, AnimationPace.NextInterval(3, anyVisible: false));
        Assert.True(AnimationPace.Interval >= TimeSpan.FromMilliseconds(40), "decorative animations stay well below the 60 frames/s render loop");
    }

    [Theory]
    [InlineData(0.0, CpuLevel.Medium, 0)]
    [InlineData(0.4, CpuLevel.Medium, 90)]
    [InlineData(0.2, CpuLevel.High, 90)]
    [InlineData(1.4, CpuLevel.Low, 180)]
    [InlineData(1.6, CpuLevel.Medium, 0)]
    public void TheArcTurnsAtItsLevelsPace(double seconds, CpuLevel level, double angle) =>
        Assert.Equal(angle, StatusDotView.AngleAt(seconds, DotSpin.For(level)), 6);

    private static TabViewModel Working(CpuLevel level)
    {
        var tab = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] }).Tabs[0];
        tab.SetCpuLevel(level, level == CpuLevel.High ? 2.8 : 0.9);
        tab.SetState(TabState.Running, null, activity: Activity.Working);
        return tab;
    }

    private static Path Arc(StatusDotView view) => view.GetVisualDescendants().OfType<Path>().First(p => p.Classes.Contains("status-spin"));
    private static double Angle(StatusDotView view) => ((RotateTransform)Arc(view).RenderTransform!).Angle;

    [Fact]
    public void ArcsStepTogetherOnlyWhileSeenAndRestWhenTheTabStops()
    {
        var now = TimeSpan.FromSeconds(10);
        var r = UiSession.Run(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            AnimationPace.Now = () => now;
            var (a, b) = (Working(CpuLevel.Medium), Working(CpuLevel.Medium));
            var (dotA, dotB) = (new StatusDotView { DataContext = a }, new StatusDotView { DataContext = b });
            var hidden = new Border { Child = dotB };
            var window = new Window { Content = new StackPanel { Children = { dotA, hidden } }, Width = 80, Height = 80 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var running = AnimationPace.IsRunning(Arc(dotA)) && AnimationPace.IsRunning(Arc(dotB));
                now = TimeSpan.FromSeconds(10.4);
                AnimationPace.Tick();
                var together = (Angle(dotA), Angle(dotB));
                // A dot on a hidden panel keeps its place: changing it would make the window draw a frame for nothing.
                hidden.IsVisible = false;
                now = TimeSpan.FromSeconds(10.8);
                AnimationPace.Tick();
                var hiddenStep = (Angle(dotA), Angle(dotB));
                // A minimized window steps nothing at all.
                window.WindowState = WindowState.Minimized;
                now = TimeSpan.FromSeconds(11.0);
                AnimationPace.Tick();
                var minimized = Angle(dotA);
                window.WindowState = WindowState.Normal;
                // The tab stops working: the arc rests at twelve o'clock and leaves the pace.
                a.SetState(TabState.Running, null, activity: Activity.Idle);
                Dispatcher.UIThread.RunJobs();
                return (running, together, hiddenStep, minimized, stopped: !AnimationPace.IsRunning(Arc(dotA)), rest: Angle(dotA));
            }
            finally
            {
                window.Close();
                AnimationPace.UseRealClock();
                TabViewModel.SpinAnimatesOverride = null;
            }
        });
        Assert.True(r.running);
        // Medium turns once every 1.6 s: 10.4 s is half a turn on, 10.8 s three quarters.
        Assert.Equal((180d, 180d), (Math.Round(r.together.Item1, 6), Math.Round(r.together.Item2, 6)));
        Assert.Equal(270, r.hiddenStep.Item1, 6);
        Assert.Equal(180, r.hiddenStep.Item2, 6);
        Assert.Equal(270, r.minimized, 6);
        Assert.True(r.stopped);
        Assert.Equal(0, r.rest);
    }

    [Fact]
    public void ADetachedDotLeavesThePace()
    {
        var r = UiSession.Run(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            var dot = new StatusDotView { DataContext = Working(CpuLevel.High) };
            var window = new Window { Content = dot };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var before = AnimationPace.IsRunning(Arc(dot));
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                return (before, after: AnimationPace.IsRunning(Arc(dot)));
            }
            finally { window.Close(); TabViewModel.SpinAnimatesOverride = null; }
        });
        Assert.True(r.before);
        Assert.False(r.after);
    }

    [Fact]
    public void AShimmerSweepsOnceOnThePaceAndRests()
    {
        var now = TimeSpan.FromSeconds(100);
        var r = UiSession.Run(() =>
        {
            AnimationPace.Now = () => now;
            var text = new ShimmerText { Text = "Press F11 for full screen" };
            var window = new Window { Content = text };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                text.Sweep();
                var start = text.Phase;
                now += ShimmerText.SweepTime / 2;
                AnimationPace.Tick();
                var half = text.Phase;
                now += ShimmerText.SweepTime;
                AnimationPace.Tick();
                return (start, half, end: text.Phase, running: AnimationPace.IsRunning(text), foreground: text.IsSet(TextBlock.ForegroundProperty));
            }
            finally { window.Close(); AnimationPace.UseRealClock(); }
        });
        Assert.Equal(0, r.start, 6);
        Assert.Equal(0.5, r.half, 6);
        Assert.Equal(ShimmerText.Rest, r.end);
        Assert.False(r.running);
        Assert.False(r.foreground);
    }

    [Fact]
    public void TheBoostRoundRunsOnThePace()
    {
        Assert.Equal(0, BoostSparks.PhaseAt(0), 6);
        Assert.Equal(0.5, BoostSparks.PhaseAt(BoostSparks.Round / 2), 6);
        Assert.Equal(0, BoostIcon.PulseAt(0), 6);
        Assert.Equal(1, BoostIcon.PulseAt(BoostSparks.Round / 2), 6);
        Assert.Equal(0.86, BoostIcon.ScaleAt(0), 6);
        Assert.Equal(1.1, BoostIcon.ScaleAt(1), 6);
    }
}
