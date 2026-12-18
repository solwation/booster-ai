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

    [Fact]
    public void TheCloseAllSpinnerHasNoStyleAnimation() =>
        Assert.DoesNotContain("<Style.Animations>", File.ReadAllText(System.IO.Path.Combine(Src(), "CloseAllWindow.axaml")));

    private static List<(string Name, bool Shown, bool Running)> Spinners(CloseAllWindow window) =>
        window.GetVisualDescendants().OfType<SpinnerArc>()
            .Select(a => (((ClosingTab)a.DataContext!).Name, a.IsVisible, AnimationPace.IsRunning(a))).ToList();

    private static MainViewModel ThreeWorkingTabs()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [.. new[] { "Atlas", "Boreal", "Cirrus" }.Select(n => new TabConfig { Name = n, Directory = "/srv/" + n.ToLowerInvariant(), Enabled = true })] });
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Running, null, activity: Activity.Working);
        return vm;
    }

    [Fact]
    public void CloseAllTurnsOnlyTheVisibleBusyRowsSpinner()
    {
        // #630: the spinner was a 60 frames/s style animation on every row, hidden or not, and ignored reduced motion.
        var r = UiSession.Run(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            var vm = ThreeWorkingTabs();
            var confirm = new CloseAllWindow(vm.PrepareCloseAll(sample: true, confirm: true));
            var op = vm.PrepareCloseAll(sample: true);
            var window = new CloseAllWindow(op);
            try
            {
                confirm.Show();
                Dispatcher.UIThread.RunJobs();
                var onConfirm = Spinners(confirm);
                confirm.Close();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                // The sample saves the first row, closed the second and failed the third.
                var busy = Spinners(window);
                op.Tabs[0].Phase = ClosePhase.Closed;
                Dispatcher.UIThread.RunJobs();
                var done = Spinners(window);
                op.Tabs[0].Phase = ClosePhase.Closing;
                TabViewModel.SpinAnimatesOverride = false;
                op.Tabs[1].Phase = ClosePhase.Saving;
                Dispatcher.UIThread.RunJobs();
                var reduced = Spinners(window);
                return (onConfirm, busy, done, reduced);
            }
            finally { window.Close(); vm.Dispose(); TabViewModel.SpinAnimatesOverride = null; }
        });
        Assert.Equal(3, r.onConfirm.Count);
        Assert.DoesNotContain(r.onConfirm, s => s.Running);
        Assert.Equal([("Atlas", true, true), ("Boreal", false, false), ("Cirrus", false, false)], r.busy);
        Assert.DoesNotContain(r.done, s => s.Running);
        // With reduced motion a newly busy row's spinner shows but stands still.
        Assert.Equal(("Boreal", true, false), r.reduced[1]);
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(10.25, 90)]
    [InlineData(3.5, 180)]
    public void TheCloseAllSpinnerTurnsOnceASecond(double seconds, double angle) => Assert.Equal(angle, SpinnerArc.AngleAt(seconds), 6);

    [Fact]
    public void AHiddenStatisticsPageThatStillLoadsHasNoIndeterminateBar()
    {
        // #630: the page hides while its token history still loads; its bar must not keep the window drawing.
        var r = UiSession.Run(() =>
        {
            using var owner = new MainViewModel(new AppConfig());
            var pending = new TaskCompletionSource<TokenReport>();
            var model = new AccountStatisticsViewModel(owner, new ModelGaugeBox("codex", "", "", []), "Standard", [], _ => pending.Task);
            var page = new AccountStatisticsView { DataContext = model };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            window.Show();
            try
            {
                _ = model.RefreshAsync();
                Dispatcher.UIThread.RunJobs();
                var bar = page.FindControl<ProgressBar>("LoadingBar")!;
                var shown = bar.IsIndeterminate;
                page.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                var hidden = bar.IsIndeterminate;
                page.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                var again = bar.IsIndeterminate;
                pending.SetResult(TokenReport.Without(TokenReportState.Available));
                Dispatcher.UIThread.RunJobs();
                return (model.IsLoading, shown, hidden, again, loaded: bar.IsIndeterminate);
            }
            finally { window.Close(); }
        });
        Assert.False(r.IsLoading);
        Assert.True(r.shown);
        Assert.False(r.hidden);
        Assert.True(r.again);
        Assert.False(r.loaded);
    }

    [Fact]
    public void NoViewOrStyleHasAnInfiniteStyleAnimation()
    {
        // #640: every continuous decorative animation runs on BoosterAI's shared AnimationPace, never a 60 frames/s XAML loop.
        var offenders = Views().SelectMany(f => Regex.Matches(File.ReadAllText(f), @"IterationCount=""INFINITE""", RegexOptions.IgnoreCase)
            .Select(_ => System.IO.Path.GetFileName(f))).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void AHiddenMaintenanceProgressViewHasNoIndeterminateBar()
    {
        // #640: MaintenanceProgressView appears both in the prompt banner and in the modal update window; hiding its ancestor
        // (such as ShowPrompt=false while IsWindowOpen=true, or MainPage.IsVisible=false) must stop the bar from animating.
        var r = UiSession.Run(() =>
        {
            using var progress = new MaintenanceProgress();
            progress.Start("Updating packages");
            var view = new MaintenanceProgressView { DataContext = progress };
            var ancestor = new Border { Child = view };
            var window = new Window { Content = ancestor, Width = 600, Height = 300 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var bar = view.FindControl<ProgressBar>("BusyBar")!;
                var shown = bar.IsIndeterminate;
                ancestor.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                var ancestorHidden = bar.IsIndeterminate;
                ancestor.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                var ancestorShown = bar.IsIndeterminate;
                view.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                var viewHidden = bar.IsIndeterminate;
                view.IsVisible = true;
                progress.Complete();
                Dispatcher.UIThread.RunJobs();
                return (shown, ancestorHidden, ancestorShown, viewHidden, completed: bar.IsIndeterminate);
            }
            finally { window.Close(); }
        });
        Assert.True(r.shown);
        Assert.False(r.ancestorHidden);
        Assert.True(r.ancestorShown);
        Assert.False(r.viewHidden);
        Assert.False(r.completed);
    }

    [Fact]
    public void HiddenMainPageProgressBarsDoNotAnimate()
    {
        // #640: the indeterminate progress bars inside MainPage (WSL restart, update, starting, system update prompt) must not
        // animate when MainPage hides or when the system update modal hides the prompt banner.
        var r = UiSession.Run(() =>
        {
            using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }], CheckForUpdates = false });
            var window = new MainWindow(vm) { Width = 1200, Height = 700 };
            window.Show();
            try
            {
                vm.ShowSampleWslDown();
                vm.WslDown.BeginRestart();
                vm.Update.ShowFakePhase("unknown-size", "9.9.9");
                vm.ShowSampleStarting();
                vm.SystemUpdate.ShowFake(null, "upgrading");
                Dispatcher.UIThread.RunJobs();

                var mainPage = window.FindControl<Grid>("MainPage")!;
                var wslBar = window.FindControl<ProgressBar>("WslRestartProgressBar")!;
                var updateBar = window.FindControl<ProgressBar>("UpdateProgressBar")!;
                var startingBar = window.FindControl<ProgressBar>("StartingProgressBar")!;
                var promptMaintBar = mainPage.GetLogicalDescendants().OfType<MaintenanceProgressView>().Single().FindControl<ProgressBar>("BusyBar")!;
                var modalMaintBar = window.FindControl<Grid>("SystemUpdateWindow")!.GetLogicalDescendants().OfType<MaintenanceProgressView>().Single().FindControl<ProgressBar>("BusyBar")!;

                var visibleState = (wslBar.IsIndeterminate, updateBar.IsIndeterminate, startingBar.IsIndeterminate, promptMaintBar.IsIndeterminate, modalMaintBar.IsIndeterminate);

                // Opening the system update modal hides ShowPrompt while IsWindowOpen=true: only the modal's bar animates.
                vm.SystemUpdate.ShowFakeWindow("run");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var modalOpenState = (promptMaintBar.IsIndeterminate, modalMaintBar.IsIndeterminate);

                // Hiding MainPage stops all three MainPage bars.
                mainPage.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                var mainHiddenState = (wslBar.IsIndeterminate, updateBar.IsIndeterminate, startingBar.IsIndeterminate, promptMaintBar.IsIndeterminate);

                // Showing MainPage resumes the three MainPage bars (prompt stays hidden while modal is open).
                mainPage.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                var mainShownState = (wslBar.IsIndeterminate, updateBar.IsIndeterminate, startingBar.IsIndeterminate, promptMaintBar.IsIndeterminate);

                return (visibleState, modalOpenState, mainHiddenState, mainShownState);
            }
            finally { window.Close(); }
        });
        Assert.Equal((true, true, true, true, false), r.visibleState);
        Assert.Equal((false, true), r.modalOpenState);
        Assert.Equal((false, false, false, false), r.mainHiddenState);
        Assert.Equal((true, true, true, false), r.mainShownState);
    }

    [Fact]
    public void VoicePromptSpinnerUsesAnimationPaceAndPausesWhenHiddenOrMinimized()
    {
        // #640: the voice spinner runs on AnimationPace via SpinnerArc, pauses when hidden/minimized, and obeys reduced motion.
        var now = TimeSpan.FromSeconds(20);
        var r = UiSession.Run(() =>
        {
            TabViewModel.SpinAnimatesOverride = true;
            AnimationPace.Now = () => now;
            var model = new VoicePromptViewModel(null, null, new("sample-mic", "Ubuntu", false, true, "claude", "standard", ""),
                [new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true))]);
            model.ShowSample("transcribing");
            var window = new VoicePromptWindow(model) { Sample = true };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var spinner = window.FindControl<SpinnerArc>("BusySpinner")!;
                var angle = () => ((RotateTransform)spinner.RenderTransform!).Angle;

                var running = AnimationPace.IsRunning(spinner);
                now = TimeSpan.FromSeconds(20.25);
                AnimationPace.Tick();
                var quarter = angle();

                // Minimized window must not step the spinner.
                window.WindowState = WindowState.Minimized;
                now = TimeSpan.FromSeconds(20.5);
                AnimationPace.Tick();
                var minimized = angle();

                // Hidden window must not step the spinner.
                window.WindowState = WindowState.Normal;
                window.IsVisible = false;
                now = TimeSpan.FromSeconds(20.75);
                AnimationPace.Tick();
                var hidden = angle();

                // Visible again: resumes stepping on the shared pace.
                window.IsVisible = true;
                now = TimeSpan.FromSeconds(20.75);
                AnimationPace.Tick();
                var resumed = angle();

                // Reduced motion: stops spinning and rests at 0.
                TabViewModel.SpinAnimatesOverride = false;
                model.ShowSample("rewriting");
                Dispatcher.UIThread.RunJobs();
                var reducedRunning = AnimationPace.IsRunning(spinner);
                var reducedAngle = angle();

                // Non-busy state with animations back on: still not spinning.
                TabViewModel.SpinAnimatesOverride = true;
                model.ShowSample("review");
                Dispatcher.UIThread.RunJobs();
                var idleRunning = AnimationPace.IsRunning(spinner);

                return (running, quarter, minimized, hidden, resumed, reducedRunning, reducedAngle, idleRunning);
            }
            finally
            {
                window.Close();
                AnimationPace.UseRealClock();
                TabViewModel.SpinAnimatesOverride = null;
            }
        });
        Assert.True(r.running);
        Assert.Equal(90, r.quarter, 6);
        Assert.Equal(90, r.minimized, 6);
        Assert.Equal(90, r.hidden, 6);
        Assert.Equal(270, r.resumed, 6);
        Assert.False(r.reducedRunning);
        Assert.Equal(0, r.reducedAngle, 6);
        Assert.False(r.idleRunning);
    }
}
