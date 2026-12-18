using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// BoosterAI logo splash and loading state in the embedded terminal view during tab startup and restart (#412):
/// never flashes "This tab can't be shown here" while a tab is starting, updating its CLI, restarting or in the brief
/// handoff before its new mirror opens, while still showing NoMirror for tabs that genuinely have no mirror.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewLoadingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-loading").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewLoadingTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel CreateVm()
    {
        var vm = new MainViewModel(new AppConfig
        {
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
        }
        return vm;
    }

    private TabMirror WriteMirror(string id, string stream, string text)
    {
        var screen = Path.Combine(_root, id + ".screen");
        File.WriteAllText(screen, new MirrorHeader(stream, 0, 80, 24, false, null, 0).Format() + text);
        return new TabMirror(_root, id);
    }

    [Fact]
    public void StartingTabShowsLoadingSplashInsteadOfNoMirror()
    {
        Loc.Use("sv");
        var vm = CreateVm();
        var tab = vm.Tabs[0];
        tab.SetState(TabState.Starting, null);
        long now = 1000;
        TabMirror? mirror = null;
        using var model = new TerminalViewModel(tab, () => mirror, () => now);

        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);
        Assert.False(model.ShowTerminal);
        Assert.Equal("Startar fliken …", model.LoadingText);

        // Even while shell is alive before cli-start (logo / CLI update), stay in loading state.
        tab.SetState(TabState.Running, null);
        tab.RefreshInputState(new TabLog(42, 100, false, null, false), DateTime.UtcNow);
        now += 250;
        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);

        // CLI auto-update shows the updating message.
        tab.RefreshInputState(new TabLog(42, 100, false, null, false) { UpdatingSince = 1000 }, DateTime.UtcNow);
        Assert.Equal("Uppdaterar agenten … 0:00 – högst 7 min", model.LoadingText);

        // Once CLI starts and mirror appears, transition straight to live terminal.
        mirror = WriteMirror("start", "s1", "hello");
        tab.RefreshInputState(new TabLog(42, 100, true, null, false) { CliStartAt = 2000 }, DateTime.UtcNow);
        now += 250;
        model.Poll();
        Assert.True(model.IsLive);
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.False(model.NoMirror);
    }

    [Fact]
    public void UpdatingSplashCountsItsTimeAndIsReleasedWhenTheUpdateEndsFailsOrOverruns()
    {
        // #586: a slow claude update (127 s on a slow network) looked like a hang; the splash shows how long it has taken.
        Loc.Use("en");
        var vm = CreateVm();
        var tab = vm.Tabs[0];
        tab.SetState(TabState.Running, null);
        long now = 1000;
        using var model = new TerminalViewModel(tab, () => null, () => now);
        var updating = new TabLog(42, 100, false, null, false) { UpdatingSince = 5000 };
        var seen = DateTime.UtcNow - TimeSpan.FromSeconds(127);
        tab.RefreshInputState(updating, null, seen);
        // Later polls of the same update keep the time it was first seen.
        tab.RefreshInputState(updating, null, seen + TimeSpan.FromSeconds(60));
        model.Poll();
        Assert.True(model.IsLoading);
        Assert.True(tab.IsUpdatingCli);
        Assert.Matches(@"^Updating agent … 2:0\d – at most 7 min$", model.LoadingText);
        var raised = new List<string?>();
        model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        // Each poll shows the time it has reached (here: another update, seen earlier, so the text moves on at once).
        tab.RefreshInputState(new TabLog(42, 100, false, null, false) { UpdatingSince = 5001 }, null, seen - TimeSpan.FromSeconds(10));
        Assert.True(tab.IsUpdatingCli);
        now += 1000;
        model.Poll();
        Assert.Contains(nameof(TerminalViewModel.LoadingText), raised);

        // update-end (success or failure alike): the flag is released and the splash is back to the start it waits for.
        tab.RefreshInputState(new TabLog(42, 100, false, null, false), null, seen + TimeSpan.FromSeconds(130));
        Assert.False(tab.IsUpdatingCli);
        Assert.Equal("Starting tab …", model.LoadingText);

        // An update-start that never ends (its end lost, the shell hung) stops counting as an update at the deadline.
        var hung = new TabLog(42, 100, false, null, false) { UpdatingSince = 9000 };
        var start = DateTime.UtcNow;
        tab.RefreshInputState(hung, null, start);
        Assert.True(tab.UpdatingAt(start + TabStatus.UpdateDeadline - TimeSpan.FromSeconds(1)));
        Assert.False(tab.UpdatingAt(start + TabStatus.UpdateDeadline));
        Assert.Null(tab.UpdateElapsed(start + TabStatus.UpdateDeadline));
        tab.RefreshInputState(new TabLog(42, 100, false, null, false) { UpdatingSince = 9001 }, null, DateTime.UtcNow - TabStatus.UpdateDeadline);
        Assert.False(tab.IsUpdatingCli);
        Assert.DoesNotContain("Updating", model.LoadingText);

        // A shell that is gone (killed in the middle of the update, no update-end logged) releases it at once.
        tab.RefreshInputState(new TabLog(42, 100, false, null, false) { UpdatingSince = 9500 }, null);
        Assert.True(tab.IsUpdatingCli);
        tab.SetState(TabState.Lost, null);
        Assert.False(tab.IsUpdatingCli);
    }

    [Fact]
    public void RestartingTabShowsSplashInsteadOfNoMirrorAndAttachesFast()
    {
        Loc.Use("en");
        var vm = CreateVm();
        var tab = vm.Tabs[0];
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        tab.RefreshInputState(new TabLog(42, 100, true, null, false) { CliStartAt = 1000 }, DateTime.UtcNow);

        long now = 1000;
        TabMirror? mirror = WriteMirror("r1", "s1", "old screen");
        using var model = new TerminalViewModel(tab, () => mirror, () => now);
        model.Poll();
        Assert.True(model.IsLive);
        Assert.True(model.ShowTerminal);

        // Begin in-place restart: immediately shows restarting splash and hides old screen.
        tab.BeginRestart(TimeSpan.FromSeconds(15), 1000, DateTime.UtcNow);
        Assert.True(model.IsLoading);
        Assert.False(model.ShowTerminal);
        Assert.False(model.NoMirror);
        Assert.Equal("Restarting tab …", model.LoadingText);

        // Old CLI exits and mirror disappears during restart: still loading, never NoMirror.
        mirror = null;
        now += 250;
        model.Poll();
        Assert.False(model.HasMirror);
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);

        // New cli-start ends Restarting slightly before bs_pty writes the new mirror: grace keeps splash!
        tab.EndRestart();
        now += 250;
        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);
        Assert.Equal("Restarting tab …", model.LoadingText);

        // Fast poll (200 ms) attaches as soon as the new mirror appears.
        mirror = WriteMirror("r2", "s2", "new screen");
        now += 250;
        model.Poll();
        Assert.True(model.IsLive);
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.False(model.NoMirror);
    }

    [Fact]
    public void ExpiredGraceOrFailedStartFallsBackToNoMirror()
    {
        var vm = CreateVm();
        var tab = vm.Tabs[0];
        tab.SetState(TabState.Starting, null);
        long now = 1000;
        using var model = new TerminalViewModel(tab, () => null, () => now);

        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);

        // Tab transitions to Running (no BeforeCli), entering grace window.
        tab.SetState(TabState.Running, null);
        now += 500;
        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.NoMirror);

        // After StartGrace (4 s) with still no mirror, NoMirror shows.
        now += (long)TerminalViewModel.StartGrace.TotalMilliseconds + 100;
        model.Poll();
        Assert.False(model.IsLoading);
        Assert.True(model.NoMirror);

        // Failed start clears loading immediately without waiting for grace.
        tab.BeginRestart(TimeSpan.FromSeconds(15), null, DateTime.UtcNow);
        Assert.True(model.IsLoading);
        tab.SetState(TabState.CliMissing, 127);
        tab.EndRestart();
        Assert.False(model.IsLoading);
        Assert.True(model.NoMirror);
    }

    private const string FirstCliLog = "10 start pid=42 starttime=100\n20 cli-start\n30 mirror-ready protocol=1\n";

    private TabSession UseSession(TabViewModel tab, string name, string output)
    {
        var session = TabSession.Open(Path.Combine(_root, name));
        tab.Session = session;
        tab.Track = session.Track("tab1");
        tab.SetState(TabState.Running, null);
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), FirstCliLog);
        WriteScreen(session, "s1", output);
        return session;
    }

    private static void WriteScreen(TabSession session, string stream, string output) =>
        File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")),
            new MirrorHeader(stream, 0, 80, 24, false, null, 0).Format() + output);

    [Fact]
    public void EstablishedTerminalSurvivesBriefLogAndHeaderGaps()
    {
        using var vm = CreateVm();
        var tab = vm.Tabs[0];
        var session = UseSession(tab, "gaps", "established");
        var log = Path.Combine(session.Directory, "tab1.log");
        var screen = Path.Combine(session.Directory, TabMirror.ScreenFile("tab1"));
        var control = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        long now = 1000;
        using var model = TerminalViewModel.For(tab, () => now);
        model.Poll();
        Assert.True(model.ShowTerminal);

        File.Delete(log);
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.False(model.NoMirror);
        Assert.StartsWith("established", model.Emulator.ScreenText());
        model.Send("missing log");
        Assert.False(File.Exists(control));

        File.WriteAllText(log, FirstCliLog);
        File.AppendAllText(screen, " recovered");
        now += 1000;
        model.Poll();
        Assert.StartsWith("established recovered", model.Emulator.ScreenText());

        File.WriteAllText(screen, "partial header");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.StartsWith("established recovered", model.Emulator.ScreenText());
        model.Paste("partial header");
        Assert.False(File.Exists(control));

        WriteScreen(session, "s1", "established recovered again");
        now += 1000;
        model.Poll();
        Assert.StartsWith("established recovered again", model.Emulator.ScreenText());
        Assert.False(model.IsLoading);

        File.WriteAllText(screen, new MirrorHeader("s1", 4096, 80, 24, false, null, 0).Format() + "replacement frame");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.StartsWith("established recovered again", model.Emulator.ScreenText());
        Assert.StartsWith("redraw ", File.ReadAllText(control));
        File.Delete(control);
        now += (long)TerminalViewModel.RedrawWait.TotalMilliseconds;
        model.Poll();
        Assert.StartsWith("replacement frame", model.Emulator.ScreenText());
        Assert.False(model.IsLoading);

        File.Delete(screen);
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        now += (long)TerminalViewModel.MirrorRecoveryGrace.TotalMilliseconds + 100;
        model.Poll();
        Assert.False(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.True(model.NoMirror);

        WriteScreen(session, "s1", "established recovered again");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        File.AppendAllText(log, "40 cli-exit rc=0\n");
        now += 1000;
        model.Poll();
        Assert.True(model.NoMirror);
        Assert.False(model.ShowTerminal);

        // A late running snapshot must not bring the exited CLI back even though its screen file still exists.
        File.WriteAllText(log, FirstCliLog);
        now += 1000;
        model.Poll();
        Assert.True(model.NoMirror);
    }

    [Fact]
    public void RestartShowsTheNewStreamEvenWhileTabStatusIsStale()
    {
        using var vm = CreateVm();
        var tab = vm.Tabs[0];
        var session = UseSession(tab, "restart", "former session");
        var log = Path.Combine(session.Directory, "tab1.log");
        var control = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        long now = 1000;
        using var model = TerminalViewModel.For(tab, () => now);
        model.Poll();
        Assert.True(model.ShowTerminal);
        File.WriteAllText(control, "alive\n");
        model.Send("queued for old stream");

        tab.BeginRestart(TimeSpan.FromSeconds(15), 20, DateTime.UtcNow);
        Assert.True(model.IsLoading);
        File.Delete(control);
        model.Send("during restart");
        Assert.False(File.Exists(control));

        // The log and screen are separate files. The readiness line may be readable before the new screen.
        const string current = FirstCliLog + "40 cli-exit rc=0\n50 cli-start\n60 mirror-ready protocol=1\n";
        File.WriteAllText(log, current);
        now += 250;
        model.Poll();
        Assert.True(model.IsLoading);
        Assert.False(model.ShowTerminal);

        WriteScreen(session, "s2", "new session");
        now += 250;
        model.Poll();
        Assert.True(tab.Restarting);
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.StartsWith("new session", model.Emulator.ScreenText());
        Assert.False(File.Exists(control));
        model.Send("new");
        Assert.Equal("keys bmV3\n", File.ReadAllText(control));
        File.Delete(control);

        // A delayed status update and a read of the previous log generation report different stale states.
        tab.EndRestart();
        tab.SetState(TabState.Starting, null);
        tab.RefreshInputState(new TabLog(42, 100, false, null, false), DateTime.UtcNow);
        File.WriteAllText(log, FirstCliLog + "40 cli-exit rc=0\n");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
        Assert.StartsWith("new session", model.Emulator.ScreenText());
        model.Send("stale log");
        Assert.False(File.Exists(control));

        File.WriteAllText(log, current);
        WriteScreen(session, "s1", "late former session");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.StartsWith("new session", model.Emulator.ScreenText());
        model.Send("stale header");
        Assert.False(File.Exists(control));

        WriteScreen(session, "s2", "new session");
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public void ReplacingTheSessionWithTheSameTrackIdChangesTheInputTarget()
    {
        using var vm = CreateVm();
        var tab = vm.Tabs[0];
        var old = UseSession(tab, "old-session", "old window");
        long now = 1000;
        using var model = TerminalViewModel.For(tab, () => now);
        model.Poll();
        Assert.True(model.ShowTerminal);

        var current = UseSession(tab, "new-session", "new window");
        model.Send("before poll");
        var oldControl = Path.Combine(old.Directory, TabMirror.ControlFile("tab1"));
        Assert.False(File.Exists(oldControl));
        model.Poll();
        Assert.True(model.ShowTerminal);
        Assert.StartsWith("new window", model.Emulator.ScreenText());
        model.Send("new");
        Assert.Equal("keys bmV3\n", File.ReadAllText(Path.Combine(current.Directory, TabMirror.ControlFile("tab1"))));
        Assert.False(File.Exists(oldControl));
    }

    [Fact]
    public void AnUnreachableShellGetsABoundedGraceAndAClosedWindowDoesNotWait()
    {
        using var vm = CreateVm();
        var tab = vm.Tabs[0];
        UseSession(tab, "lost-shell", "running");
        long now = 1000;
        using var model = TerminalViewModel.For(tab, () => now);
        model.Poll();
        Assert.True(model.ShowTerminal);

        tab.SetState(TabState.Lost, null);
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        now += (long)TerminalViewModel.MirrorRecoveryGrace.TotalMilliseconds;
        model.Poll();
        Assert.True(model.NoMirror);

        tab.SetState(TabState.Running, null);
        now += 1000;
        model.Poll();
        Assert.True(model.ShowTerminal);
        tab.WindowClosed = true;
        now += 1000;
        model.Poll();
        Assert.True(model.NoMirror);
    }

    [Fact]
    public void LoadingViewRendersInSingleAndMultiPaneWithoutNoMirror()
    {
        var (singleLoad, singleText, singleNoMirror, pane0Load, pane0Text, pane1Canvas) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = CreateVm();
            vm.Tabs[0].SetState(TabState.Running, null, activity: Activity.Idle);
            vm.Tabs[0].BeginRestart(TimeSpan.FromSeconds(15), null, DateTime.UtcNow);
            vm.Tabs[1].SetState(TabState.Running, null, activity: Activity.Idle);

            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0], t => TerminalViewModel.Sample(t, noMirror: false));
                Dispatcher.UIThread.RunJobs();
                var singleView = window.TerminalViewControl.PaneViews[0].FindControl<StackPanel>("LoadingView")!.IsVisible;
                var singleTxt = window.TerminalViewControl.PaneViews[0].FindControl<TextBlock>("LoadingTextBlock")!.Text;
                var singleNoM = window.TerminalModel!.NoMirror;

                window.SetTerminalLayout("split-h");
                Dispatcher.UIThread.RunJobs();
                var p0 = window.TerminalViewControl.PaneViews[0];
                var p1 = window.TerminalViewControl.PaneViews[1];
                return (singleView, singleTxt, singleNoM,
                    p0.FindControl<StackPanel>("LoadingView")!.IsVisible,
                    p0.FindControl<TextBlock>("LoadingTextBlock")!.Text,
                    p1.FindControl<TerminalCanvas>("Canvas")!.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.True(singleLoad);
        Assert.Equal("Startar om fliken …", singleText);
        Assert.False(singleNoMirror);
        Assert.True(pane0Load);
        Assert.Equal("Startar om fliken …", pane0Text);
        Assert.True(pane1Canvas);
    }
}
