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

    private sealed class Fake
    {
        public readonly Dictionary<string, nint> Marked = [];
        public readonly Dictionary<nint, bool> Visible = [];
        public readonly List<string> Calls = [];
        public TerminalHider Attach(TerminalHider h)
        {
            h.Find = n => Marked.GetValueOrDefault(n);
            h.Exists = Visible.ContainsKey;
            h.IsVisible = w => Visible.GetValueOrDefault(w);
            h.Hide = w => { Visible[w] = false; Calls.Add("hide " + w); };
            h.Show = w => { Visible[w] = true; Calls.Add("show " + w); };
            return h;
        }
        public nint Open(string name, nint hwnd) { Marked[name] = hwnd; Visible[hwnd] = true; return hwnd; }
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
