using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The ghost WSL window (#368, #393): the owned terminal windows are hidden by default, shown by the setting "Show the WSL window
/// behind BoosterAI" and never shown on exit or an update restart, with the window handling replaced.
/// </summary>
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
        TestFolder.Delete(_root);
    }

    /// <summary>Windows as the hider sees them; locked, since <see cref="TerminalHider.Watch"/> looks from another thread.</summary>
    private sealed class Fake
    {
        public readonly Dictionary<string, nint> Marked = [];
        public readonly Dictionary<nint, bool> Visible = [];
        public readonly List<string> Calls = [];
        public bool CloseWorks = true;
        private readonly object _gate = new();
        public TerminalHider Attach(TerminalHider h)
        {
            h.Find = n => { lock (_gate) return Marked.GetValueOrDefault(n); };
            h.Exists = w => { lock (_gate) return Visible.ContainsKey(w); };
            h.IsVisible = w => { lock (_gate) return Visible.GetValueOrDefault(w); };
            h.Hide = w => { lock (_gate) { Visible[w] = false; Calls.Add("hide " + w); } };
            h.Show = w => { lock (_gate) { Visible[w] = true; Calls.Add("show " + w); } };
            h.Close = w => { lock (_gate) { Calls.Add("close " + w); if (CloseWorks) { Visible.Remove(w); foreach (var n in Marked.Where(m => m.Value == w).Select(m => m.Key).ToList()) Marked.Remove(n); } } };
            return h;
        }
        public nint Open(string name, nint hwnd) { lock (_gate) { Marked[name] = hwnd; Visible[hwnd] = true; } return hwnd; }
        public void Bring(nint hwnd) { lock (_gate) Visible[hwnd] = true; }
        /// <summary>Windows Terminal closes the window by itself once its last tab ended.</summary>
        public void Gone(string name) { lock (_gate) { if (Marked.Remove(name, out var w)) Visible.Remove(w); } }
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
    public async Task AnUpdateRestartWithTheDefaultSettingNeverShowsTheWindowAndTheNewInstanceKeepsItHidden()
    {
        TerminalHider.Supported = true;
        var key = Guid.NewGuid().ToString("N");
        var tab = new TabConfig { Id = "atlas-" + key, Name = "atlas-" + key, Llm = "codex", Enabled = true };
        var dir = Path.Combine(_root, "sessions", "20261205-090000");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tab1.log"), "1 start pid=10 starttime=100\n2 cli-start\n");
        File.WriteAllText(Path.Combine(dir, "tab1.tab.json"), System.Text.Json.JsonSerializer.Serialize(tab, ConfigJsonContext.Default.TabConfig));
        ConfigStore.Save(new AppConfig { Tabs = [tab] }); // the default: ShowWsl off
        var f = new Fake();

        var before = new MainViewModel(ConfigStore.Load()); // the instance that installs the update
        Assert.True(before.TerminalHider.On);
        f.Attach(before.TerminalHider);
        f.Open("BoosterAI-20261205-090000", 7);
        before.TerminalHider.Keep(["BoosterAI-20261205-090000"]);
        before.TerminalHider.Release(); // the update's Shutdown: App's Exit handler
        Assert.Equal(["hide 7"], f.Seen()); // no show: the window does not flash up between the two instances
        Assert.False(f.IsVisible(7));

        var vm = new MainViewModel(ConfigStore.Load()); // the updated instance
        Assert.True(vm.TerminalsHidden);
        Assert.True(vm.TerminalHider.On);
        Quick(f.Attach(vm.TerminalHider));
        var found = TabSession.FindRunning(Path.Combine(_root, "sessions"), pid => pid == 10 ? 100 : null, includeEnded: true);
        Assert.Single(vm.RestoreTabs(found)); // the running tab is taken over
        await Task.Delay(30);
        Assert.Equal(["hide 7"], f.Seen()); // already hidden: nothing to do, and nothing is shown
        f.Bring(7); // Windows Terminal brings it forward for a command
        await f.Until(x => !x.IsVisible(7)); // hidden by the rejoin's watch, no status poll ran
        vm.TerminalHider.Release();
        await vm.TerminalHider.WatchTask;
        Assert.DoesNotContain(f.Seen(), c => c.StartsWith("show", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAllWithTheDefaultSettingHidesTheNewWindowAsSoonAsItIsMarkedWithoutAPoll()
    {
        TerminalHider.Supported = true;
        var name = "atlas-" + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = false,
            Tabs = [new() { Name = name, Directory = "~/atlas", Llm = "claude", Enabled = true }],
        });
        var f = new Fake();
        Quick(f.Attach(vm.TerminalHider));

        Assert.True(await vm.LaunchAsync());
        Assert.True(Assert.Single(TestTerminal.For(name)).Hidden); // the placement watcher hides the new window the moment it is identified
        var window = vm.Tabs[0].Session!.WindowName;
        await Task.Delay(30);
        f.Open(window, 8); // Windows Terminal opens the window, the placement watcher marks it a moment later
        await f.Until(x => !x.IsVisible(8));
        f.Bring(8); // brought forward again for an arranging move-tab command, or shown maximized by the placement
        await f.Until(x => !x.IsVisible(8));
        Assert.Equal(["hide 8", "hide 8"], f.Seen());
        vm.ShowWsl = true;
        await vm.HideTask;
        await vm.TerminalHider.WatchTask;
        Assert.True(f.IsVisible(8));
    }

    [Fact]
    public async Task TheWatchEndsAfterItsTimeAndNeitherHidesNorShowsAfterExit()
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
        h.Release(); // exit
        await h.WatchTask;
        Assert.False(f.IsVisible(1)); // never shown on exit (#393)
        f.Bring(1);
        await Task.Delay(30);
        Assert.Equal(["hide 1"], f.Seen()); // and never hidden after it
    }

    [Fact]
    public void TheDefaultSettingHidesTheWindowsFromTheFirstPollAfterStartUpAndTheSettingOnDoesNot()
    {
        TerminalHider.Supported = true;
        Assert.False(new MainViewModel(new AppConfig { ShowWsl = true }).TerminalHider.On);
        var vm = new MainViewModel(new AppConfig());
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
    public void ExitShowsNoWindowWhetherHiddenByThisRunOrLeftHiddenByAnEarlierOne()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Visible[1] = false; // left hidden by an earlier instance (an update restart, or one that was killed)
        f.Open("w2", 2);
        h.Resume();
        h.Keep(["w1", "w2"]);
        Assert.Equal(["hide 2"], f.Calls); // the hidden one is not hidden again
        f.Calls.Clear();
        h.Release();
        Assert.Empty(f.Calls); // before #393 both were shown here, and the WSL window flashed up after BoosterAI closed
        Assert.False(h.On);
        Assert.False(f.IsVisible(1) || f.IsVisible(2));
    }

    [Fact]
    public void TurningTheSettingOnShowsRememberedWindowsAndSkipsDestroyedOnes()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider());
        f.Open("w1", 1); f.Open("w2", 2);
        h.Set(true, ["w1", "w2"]);
        f.Visible.Remove(2); // closed by the user while hidden
        f.Calls.Clear();
        h.Set(false, []);
        Assert.Equal(["show 1"], f.Calls);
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
    public async Task TheSettingShowsTheWindowsAtOnceHidesThemWhenOffAndIsSaved()
    {
        Assert.False(new AppConfig().ShowWsl);
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Enabled = true }] });
        vm.Tabs[0].Session = new TabSession(Path.Combine(_root, "sessions"), new DateTime(2026, 12, 7, 9, 0, 0));
        var window = vm.Tabs[0].Session!.WindowName;
        var f = new Fake();
        f.Attach(vm.TerminalHider);
        f.Open(window, 3); f.Visible[3] = false;
        Assert.True(vm.TerminalsHidden);
        vm.ShowWsl = true;
        await vm.HideTask;
        Assert.False(vm.TerminalHider.On);
        Assert.True(f.IsVisible(3));
        Assert.True(ConfigStore.Load().ShowWsl);
        Assert.False(new MainViewModel(ConfigStore.Load()).TerminalsHidden);
        vm.ShowWsl = false;
        await vm.HideTask;
        Assert.True(vm.TerminalHider.On);
        Assert.False(f.IsVisible(3));
        Assert.False(ConfigStore.Load().ShowWsl);
        Assert.Equal(["show 3", "hide 3"], f.Seen());
        vm.TerminalsHidden = false; // the terminal view's "Open in Windows Terminal" turns the setting on
        await vm.HideTask;
        Assert.True(vm.ShowWsl);
        Assert.True(f.IsVisible(3));
    }

    [Fact]
    public async Task ExitClosingWaitsForWindowsThatCloseThemselvesAndAsksTheRestToClose()
    {
        var f = new Fake();
        var h = f.Attach(new TerminalHider { CloseEvery = TimeSpan.FromMilliseconds(5) });
        f.Open("w1", 1); f.Open("w2", 2); f.Visible[1] = f.Visible[2] = false;
        // The call polls w1 as still there synchronously before its first await; w1 then closes by itself with no clock involved,
        // so a loaded runner cannot make the grace end before it (which would also ask w1 to close).
        var closing = h.CloseWindowsAsync(["w1", "w2", "w3"], TimeSpan.FromSeconds(2));
        f.Gone("w1"); // its last tab ended: Windows Terminal closes it
        Assert.Empty(await closing);
        Assert.Equal(["close 2"], f.Seen()); // only the window still there is asked, and none is shown

        f.Open("w4", 4);
        f.CloseWorks = false; // a window that does not close
        Assert.Equal(["w4"], await h.CloseWindowsAsync(["w4"], TimeSpan.FromMilliseconds(20)));
    }

    [Fact]
    public void ARowClickWhileHiddenGoesToTheEmbeddedTerminalSeamAndNotToWindowsTerminal()
    {
        TerminalHider.Supported = true;
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Enabled = true }] });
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
        tab.Track = new TabTrack("/s/lib", "/s", "tab1", Headless: true);
        Assert.True(vm.ShowTerminal(tab));
        Assert.Equal([tab], opened);
        Assert.Same(Task.CompletedTask, vm.ShowTask);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public void ASavedHideWslOfEitherValueGivesTheHiddenDefaultAndKeepsEveryOtherSetting(string hideWsl)
    {
        File.WriteAllText(ConfigStore.PathOnDisk, "{ \"HideWsl\": " + hideWsl + ", \"HideUnchecked\": true, \"MinimizeToTray\": false, \"ZoomPercent\": 80, "
            + "\"Language\": \"en\", \"WslDistro\": \"Debian\", \"Tabs\": [ { \"Name\": \"Atlas\", \"Directory\": \"~/atlas\" } ] }");
        var cfg = ConfigStore.Load();
        Assert.False(cfg.ShowWsl); // the old toggle, on or off, gives way to the new default: hidden (#393)
        Assert.True(new MainViewModel(cfg).TerminalsHidden);
        Assert.True(cfg.HideUnchecked);
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Resolve(cfg.CloseButton, CloseButtonPolicy.TrayPlatform)); // the old checkbox off (#657)
        Assert.Equal(80, cfg.ZoomPercent);
        Assert.Equal("en", cfg.Language);
        Assert.Equal("Debian", cfg.WslDistro);
        Assert.Equal("Atlas", Assert.Single(cfg.Tabs).Name);

        ConfigStore.Save(cfg);
        var saved = File.ReadAllText(ConfigStore.PathOnDisk);
        Assert.DoesNotContain("HideWsl", saved); // the old key is dropped at the first save
        Assert.Contains("\"ShowWsl\": false", saved);
        cfg.ShowWsl = true;
        ConfigStore.Save(cfg);
        Assert.True(ConfigStore.Load().ShowWsl); // the new setting is kept between runs
    }
}
