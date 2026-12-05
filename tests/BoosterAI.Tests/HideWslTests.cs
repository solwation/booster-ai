using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>"Hide WSL" (#368): the owned terminal windows are hidden and shown with the window handling replaced.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class HideWslTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-hide-wsl-" + Guid.NewGuid().ToString("N"));
    private readonly bool _supported = TerminalHider.Supported;

    public HideWslTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        TerminalHider.Supported = _supported;
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Windows as the hider sees them; locked, since <see cref="TerminalHider.Watch"/> looks from another thread.</summary>
    private sealed class Fake
    {
        public readonly Dictionary<string, nint> Marked = [];
        public readonly Dictionary<nint, bool> Visible = [];
        public readonly List<string> Calls = [];
        private readonly object _gate = new();
        public TerminalHider Attach(TerminalHider h)
        {
            h.Find = n => { lock (_gate) return Marked.GetValueOrDefault(n); };
            h.Exists = w => { lock (_gate) return Visible.ContainsKey(w); };
            h.IsVisible = w => { lock (_gate) return Visible.GetValueOrDefault(w); };
            h.Hide = w => { lock (_gate) { Visible[w] = false; Calls.Add("hide " + w); } };
            h.Show = w => { lock (_gate) { Visible[w] = true; Calls.Add("show " + w); } };
            return h;
        }
        public nint Open(string name, nint hwnd) { lock (_gate) { Marked[name] = hwnd; Visible[hwnd] = true; } return hwnd; }
        public void Bring(nint hwnd) { lock (_gate) Visible[hwnd] = true; }
        public string[] Seen() { lock (_gate) return [.. Calls]; }
        public bool IsVisible(nint hwnd) { lock (_gate) return Visible.GetValueOrDefault(hwnd); }

        /// <summary>Waits until <paramref name="done"/> holds; the watch looks every few milliseconds in these tests.</summary>
        public async Task Until(Func<Fake, bool> done)
        {
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!done(this))
            {
                Assert.True(wait.Elapsed < TimeSpan.FromSeconds(10), "timed out; calls: " + string.Join(", ", Seen()));
                await Task.Delay(5);
            }
        }
    }

    private static TerminalHider Quick(TerminalHider h, TimeSpan? watchFor = null)
    {
        h.WatchEvery = TimeSpan.FromMilliseconds(5);
        h.WatchFor = watchFor ?? TimeSpan.FromSeconds(30);
        return h;
    }

    [Fact]
    public async Task ARestartWithTheSavedSettingHidesTheRejoinedWindowsAsSoonAsTheirTabsAreFoundWithoutAPoll()
    {
        TerminalHider.Supported = true;
        var key = Guid.NewGuid().ToString("N");
        var tab = new TabConfig { Id = "atlas-" + key, Name = "atlas-" + key, Llm = "codex", Enabled = true };
        var dir = Path.Combine(_root, "sessions", "20261205-090000");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tab1.log"), "1 start pid=10 starttime=100\n2 cli-start\n");
        File.WriteAllText(Path.Combine(dir, "tab1.tab.json"), System.Text.Json.JsonSerializer.Serialize(tab, ConfigJsonContext.Default.TabConfig));
        ConfigStore.Save(new AppConfig { HideWsl = true, Tabs = [tab] });

        var vm = new MainViewModel(ConfigStore.Load()); // the restarted app, with the setting saved by the previous run
        Assert.True(vm.TerminalsHidden); // the toggle shows On
        Assert.True(vm.TerminalHider.On);
        var f = new Fake();
        Quick(f.Attach(vm.TerminalHider));
        f.Open("BoosterAI-20261205-090000", 7); // the previous run showed it as it exited
        var found = TabSession.FindRunning(Path.Combine(_root, "sessions"), pid => pid == 10 ? 100 : null, includeEnded: true);
        Assert.Single(vm.RestoreTabs(found));

        await f.Until(x => !x.IsVisible(7)); // hidden by the rejoin itself: no status poll ran
        Assert.Equal(["hide 7"], f.Seen());
        vm.TerminalHider.ShowAll();
        await vm.TerminalHider.WatchTask;
        Assert.True(f.IsVisible(7));
    }

    [Fact]
    public async Task StartAllWithTheSettingOnHidesTheNewWindowAsSoonAsItIsMarkedWithoutAPoll()
    {
        TerminalHider.Supported = true;
        var name = "atlas-" + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig
        {
            HideWsl = true, Notifications = false,
            Tabs = [new() { Name = name, Directory = "~/atlas", Llm = "claude", Enabled = true }],
        });
        var f = new Fake();
        Quick(f.Attach(vm.TerminalHider));

        Assert.True(await vm.LaunchAsync());
        var window = vm.Tabs[0].Session!.WindowName;
        await Task.Delay(30);
        f.Open(window, 8); // Windows Terminal opens the window, the placement watcher marks it a moment later
        await f.Until(x => !x.IsVisible(8));
        f.Bring(8); // brought forward again for an arranging move-tab command, or shown maximized by the placement
        await f.Until(x => !x.IsVisible(8));
        Assert.Equal(["hide 8", "hide 8"], f.Seen());
        vm.TerminalsHidden = false;
        await vm.HideTask;
        await vm.TerminalHider.WatchTask;
        Assert.True(f.IsVisible(8));
    }

    [Fact]
    public async Task TheWatchEndsAfterItsTimeAndNeverHidesWhileOffOrAfterExit()
    {
        var f = new Fake();
        var h = Quick(f.Attach(new TerminalHider()));
        h.Watch(["w1"]); // off: nothing is watched
        Assert.True(h.WatchTask.IsCompleted);

        h.Resume();
        Quick(h, TimeSpan.FromMilliseconds(50)).Watch(["w1"]);
        await h.WatchTask;
        f.Open("w1", 1);
        await Task.Delay(30);
        Assert.Empty(f.Seen()); // ended after its time: the status poll's Keep takes over

        Quick(h).Watch(["w1"]);
        await f.Until(x => !x.IsVisible(1));
        h.ShowAll(); // exit
        await h.WatchTask;
        f.Bring(1);
        await Task.Delay(30);
        Assert.Equal(["hide 1", "show 1"], f.Seen());
        Assert.True(f.IsVisible(1));
    }

    [Fact]
    public void ASavedSettingHidesTheWindowsFromTheFirstPollAfterStartUp()
    {
        TerminalHider.Supported = true;
        var vm = new MainViewModel(new AppConfig { HideWsl = true });
        var f = new Fake();
        f.Attach(vm.TerminalHider);
        f.Open("w1", 1);
        Assert.True(vm.TerminalHider.On);
        vm.TerminalHider.Keep(["w1"]);
        Assert.Equal(["hide 1"], f.Calls);
    }

    [Fact]
    public void OnHidesEveryOwnedWindowOnceAndOffShowsThemWithoutActivating()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Open("w2", 2);
        h.Set(true, ["w1", "w2", "w3"]); // w3 has no window: nothing to do
        Assert.Equal(["hide 1", "hide 2"], f.Calls);
        h.Keep(["w1", "w2"]);
        Assert.Equal(2, f.Calls.Count); // already hidden: not hidden again
        f.Calls.Clear();
        h.Set(false, ["w1", "w2"]);
        Assert.Equal(["show 1", "show 2"], f.Calls.Order());
        Assert.False(h.On);
        h.Keep(["w1"]);
        Assert.Equal(2, f.Calls.Count);
    }

    [Fact]
    public void AWindowOpenedOrBroughtBackWhileOnIsHiddenAtTheNextKeep()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        h.Set(true, ["w1"]); // no window yet
        f.Open("w1", 5); // a launch opens it
        h.Keep(["w1"]);
        Assert.Equal(["hide 5"], f.Calls);
        f.Visible[5] = true; // wt shows it again for a new tab
        h.Keep(["w1"]);
        Assert.Equal(["hide 5", "hide 5"], f.Calls);
    }

    [Fact]
    public void ShowAllOnExitShowsRememberedWindowsAndSkipsDestroyedOnes()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Open("w2", 2);
        h.Set(true, ["w1", "w2"]);
        f.Visible.Remove(2); // closed by the user while hidden
        f.Calls.Clear();
        h.ShowAll();
        Assert.Equal(["show 1"], f.Calls);
        Assert.False(h.On);
    }

    [Fact]
    public void ShowAllOnExitAlsoShowsAnOwnedWindowThatWasAlreadyHiddenAtResume()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Visible[1] = false; // left hidden by an instance that was killed (#372)
        f.Open("w2", 2);
        f.Visible[9] = false; // an invisible window BoosterAI does not own: never shown
        h.Resume();
        h.Keep(["w1", "w2"]);
        Assert.Equal(["hide 2"], f.Calls); // the hidden one is not hidden again
        f.Calls.Clear();
        h.ShowAll();
        Assert.Equal(["show 1", "show 2"], f.Calls.Order());
        Assert.False(h.On);
    }

    [Fact]
    public void OffAlsoShowsAnInvisibleOwnedWindowLeftBehindByACrashedInstance()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Visible[1] = false;
        h.Set(false, ["w1"]);
        Assert.Equal(["show 1"], f.Calls);
    }

    [Fact]
    public async Task TheToggleIsSavedAtOnceAndLoadedFromTheConfig()
    {
        Assert.False(new AppConfig().HideWsl);
        var vm = new MainViewModel(new AppConfig());
        var f = new Fake();
        f.Attach(vm.TerminalHider);
        vm.TerminalsHidden = true;
        await vm.HideTask;
        Assert.True(vm.TerminalHider.On);
        Assert.True(ConfigStore.Load().HideWsl);
        Assert.True(new MainViewModel(ConfigStore.Load()).TerminalsHidden);
        vm.TerminalsHidden = false;
        await vm.HideTask;
        Assert.False(vm.TerminalHider.On);
        Assert.False(ConfigStore.Load().HideWsl);
    }

    [Fact]
    public void ARowClickWhileHiddenGoesToTheEmbeddedTerminalSeamAndNotToWindowsTerminal()
    {
        TerminalHider.Supported = true;
        var vm = new MainViewModel(new AppConfig { HideWsl = true, Tabs = [new() { Name = "Atlas", Enabled = true }] });
        var tab = vm.Tabs.Single();
        var opened = new List<TabViewModel>();
        vm.EmbeddedTerminalRequested += opened.Add;
        Assert.True(vm.ShowTerminal(tab));
        Assert.Equal([tab], opened);
        Assert.Same(Task.CompletedTask, vm.ShowTask); // no focus command was queued
        vm.TerminalsHidden = false;
        opened.Clear();
        vm.ShowTerminal(tab);
        Assert.Empty(opened);
    }
}
