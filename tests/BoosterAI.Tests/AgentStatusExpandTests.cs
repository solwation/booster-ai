using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #292: the agent's status block unfolds under its row and folds away (height and opacity), at once without system
/// animations; while it shows, a tab outside a group gets the subtab group's card on its own, and a tab in a group keeps
/// its group's card with the status inside it.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AgentStatusExpandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-statusexpand-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public AgentStatusExpandTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    /// <summary>Atlas with subtab Atlas-api, and Boreal outside any group; all running with the status channel on.</summary>
    private static MainViewModel Build()
    {
        var vm = new MainViewModel(new AppConfig
        {
            TabStatusChannel = true,
            Tabs = [
                new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, SubTabs = [new() { Name = "Atlas-api" }] },
                new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }],
        });
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Running, null, activity: Activity.Working);
        return vm;
    }

    private static void ShowStatus(MainViewModel vm, TabViewModel tab) =>
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Working, "Running the tests",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), [], []));

    private static void HideStatus(MainViewModel vm, TabViewModel tab) => vm.UpdateChannel(tab, TabChannelState.Empty);

    private static ExpandPanel Block(Window window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<ExpandPanel>().Single(p => p.DataContext == tab && p.Classes.Contains("agent-status-expand"));

    private static Border Segment(Window window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("segment") && b.DataContext == tab);

    private static void Pump()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Runs <paramref name="work"/> on a shown main window with animations on or off, restoring the setting afterwards.</summary>
    private static T Run<T>(bool animate, Func<MainWindow, MainViewModel, T> work) => UiSession.Run(() =>
    {
        var before = ExpandPanel.Animate;
        ExpandPanel.Animate = animate;
        Loc.Use("en");
        var vm = Build();
        var window = new MainWindow(vm) { Width = 1200, Height = 700 };
        window.Show();
        try
        {
            Pump();
            return work(window, vm);
        }
        finally
        {
            window.Close();
            ExpandPanel.Animate = before;
        }
    });

    [Fact]
    public void WithoutAnimationsTheBlockShowsAndHidesAtOnce()
    {
        var steps = Run(animate: false, (window, vm) =>
        {
            var boreal = vm.Tabs.Single(t => t.Name == "Boreal");
            var block = Block(window, boreal);
            var seen = new List<(bool Visible, bool Open, double Height, double Opacity, bool Card, bool Top, bool Bottom)>();
            void Look()
            {
                var segment = Segment(window, boreal);
                seen.Add((block.IsVisible, block.IsOpen, block.IsVisible ? block.Bounds.Height : 0, block.Opacity, boreal.OnCard,
                    segment.Classes.Contains("top"), segment.Classes.Contains("bottom")));
            }
            Look();
            ShowStatus(vm, boreal);
            window.UpdateLayout();
            Look();
            HideStatus(vm, boreal);
            window.UpdateLayout();
            Look();
            return seen;
        });
        Assert.Equal((false, false, 0, 0, false, false, false), steps[0]);
        Assert.True(steps[1].Visible && steps[1].Open && steps[1].Card && steps[1].Top && steps[1].Bottom, steps[1].ToString());
        Assert.True(steps[1].Height > 10, steps[1].ToString());
        Assert.Equal(1, steps[1].Opacity);
        Assert.Equal((false, false, 0, 0, false, false, false), steps[2]);
    }

    /// <summary>
    /// How much the animated test stretches the animation (#329): 220/180 ms become 1.8/1.4 s, so even a sample gap of
    /// several hundred milliseconds on a loaded machine still sees the block part-way, while the test stays a few seconds.
    /// </summary>
    private const double Slow = 8;

    [Fact]
    public void WithAnimationsTheBlockUnfoldsAndFoldsAway()
    {
        var before = ExpandPanel.DurationScale;
        ExpandPanel.DurationScale = Slow;
        try { CheckUnfoldAndFold(); }
        finally { ExpandPanel.DurationScale = before; }
    }

    private void CheckUnfoldAndFold()
    {
        var (unfold, fold, full) = Run(animate: true, (window, vm) =>
        {
            var boreal = vm.Tabs.Single(t => t.Name == "Boreal");
            var block = Block(window, boreal);
            List<(double Height, double Opacity, bool Open, bool Card)> Watch(Func<bool> done)
            {
                // The headless animation clock follows real time: sample until the end state is reached (and a few samples
                // more), not for a fixed time, so a slow machine only takes longer; 15 s is a safety net against a hang.
                var samples = new List<(double, double, bool, bool)>();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var after = 0;
                while (after < 5 && clock.Elapsed < TimeSpan.FromSeconds(15))
                {
                    Pump();
                    window.UpdateLayout();
                    samples.Add((block.IsVisible ? block.Bounds.Height : 0, block.Opacity, block.IsOpen, boreal.OnCard));
                    if (done()) after++;
                    Thread.Sleep(20);
                }
                return samples;
            }
            ShowStatus(vm, boreal);
            var unfold = Watch(() => block.Opacity >= 1);
            var full = block.Child!.DesiredSize.Height;
            HideStatus(vm, boreal);
            var fold = Watch(() => !block.IsOpen);
            return (unfold, fold, full);
        });
        Assert.True(full > 10, full.ToString());
        // Unfolding: open and on its card from the start, the height grows to the full block and the opacity to 1.
        Assert.All(unfold, s => Assert.True(s.Open && s.Card));
        Assert.Contains(unfold, s => s.Height > 0.5 && s.Height < full - 0.5);
        Assert.Contains(unfold, s => s.Opacity > 0.01 && s.Opacity < 0.99);
        Assert.Equal(full, unfold[^1].Height, 1);
        Assert.Equal(1, unfold[^1].Opacity, 3);
        Assert.True(unfold.Zip(unfold.Skip(1)).All(p => p.Second.Height >= p.First.Height - 0.01), string.Join(", ", unfold));
        // Folding: the card stays while the block shrinks, then both go.
        Assert.True(fold[0].Open && fold[0].Card, fold[0].ToString());
        Assert.Contains(fold, s => s.Open && s.Height > 0.5 && s.Height < full - 0.5);
        Assert.Equal((0, 0, false, false), fold[^1]);
        Assert.True(fold.Zip(fold.Skip(1)).All(p => p.Second.Height <= p.First.Height + 0.01), string.Join(", ", fold));
    }

    [Fact]
    public void ATabInAGroupKeepsItsGroupsCard()
    {
        var steps = Run(animate: false, (window, vm) =>
        {
            var atlas = vm.Tabs.Single(t => t.Name == "Atlas");
            var api = vm.Tabs.Single(t => t.Name == "Atlas-api");
            string Classes(TabViewModel tab) => string.Join(" ", Segment(window, tab).Classes.Where(c => c is "grouped" or "top" or "bottom").Order());
            var before = (Classes(atlas), Classes(api));
            ShowStatus(vm, atlas);
            ShowStatus(vm, api);
            window.UpdateLayout();
            var shown = (Classes(atlas), Classes(api), Block(window, atlas).IsVisible, Block(window, api).IsVisible,
                Block(window, api).GetVisualAncestors().Contains(Segment(window, api)));
            return (before, shown);
        });
        Assert.Equal(("grouped top", "bottom grouped"), steps.before);
        // The same segments as before: no card of its own (top and bottom) inside the group, the status inside its segment.
        Assert.Equal(("grouped top", "bottom grouped", true, true, true), steps.shown);
    }

    [Fact]
    public void TheCardFollowsTheOpenBlock()
    {
        var vm = Build();
        var atlas = vm.Tabs[0];
        var api = vm.Tabs[1];
        var boreal = vm.Tabs[2];
        var raised = new List<string?>();
        boreal.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.False(boreal.OnCard);
        boreal.AgentStatusOpen = true;
        Assert.True(boreal.OnCard && boreal.CardTop && boreal.CardBottom);
        Assert.Contains(nameof(TabViewModel.OnCard), raised);
        Assert.Contains(nameof(TabViewModel.CardTop), raised);
        Assert.Contains(nameof(TabViewModel.CardBottom), raised);
        boreal.AgentStatusOpen = false;
        Assert.False(boreal.OnCard || boreal.CardTop || boreal.CardBottom);

        // In a group the group's own top and bottom stay.
        atlas.AgentStatusOpen = true;
        api.AgentStatusOpen = true;
        Assert.True(atlas.OnCard && atlas.CardTop && !atlas.CardBottom);
        Assert.True(api.OnCard && !api.CardTop && api.CardBottom);
    }
}
