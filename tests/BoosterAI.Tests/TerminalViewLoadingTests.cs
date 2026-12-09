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
        Assert.Equal("Uppdaterar agenten …", model.LoadingText);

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
