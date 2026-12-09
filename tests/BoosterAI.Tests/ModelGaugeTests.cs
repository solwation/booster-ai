using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The start page's model gauges (#431): one gauge per known window of the accounts the tabs use, in the tab list's order; unknown
/// windows get none; the least used one is highlighted; the row only takes room the tab list can spare; a setting (on by default) hides it.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ModelGaugeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-gauges-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    public ModelGaugeTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static LimitRow Row(string label, double? used, bool absent = false, bool credits = false) =>
        LimitRow.For(label, used is { } u ? new LimitWindow(u, Now.AddHours(2)) : null, Now, absent: absent, credits: credits);

    private static ModelGaugeSource Source(string agent, string key, string account, params LimitRow[] windows) => new(agent, key, account, windows, []);

    [Fact]
    public void GaugesFollowTheSourcesAndSkipUnknownAndAbsentWindows()
    {
        var gauges = ModelGauges.Build(
        [
            Source("claude", "", "Privat", Row("5 h", 37), Row("Vecka", 62), Row("Fable", null)),
            Source("codex", "", "Standard", Row("5 h", null, absent: true), Row("Vecka", null)),
            Source("agy", "", "", Row("5 h", 28), Row("Vecka", 44)),
        ]);
        Assert.Equal(["claude · 5 h", "claude · Vecka", "agy · 5 h", "agy · Vecka"], gauges.Select(g => g.Caption));
        Assert.DoesNotContain(gauges, g => g.Used == 0); // unknown is never shown as 0 %
        Assert.Equal("37 %", gauges[0].PercentText);
        Assert.Equal("", gauges[0].Account); // one claude account in use: not named
        Assert.Contains("återställs", gauges[0].Tip);
    }

    [Fact]
    public void AnAgentWithSeveralAccountsInUseNamesThem()
    {
        var gauges = ModelGauges.Build([Source("claude", "", "Privat", Row("5 h", 10)), Source("claude", "/w", "Work", Row("5 h", 50))]);
        Assert.Equal(["claude Privat · 5 h", "claude Work · 5 h"], gauges.Select(g => g.Caption));
        Assert.Contains("Konto: Work", gauges[1].Tip);
    }

    [Fact]
    public void TheLeastUsedWindowIsHighlighted()
    {
        var gauges = ModelGauges.Build([Source("claude", "", "", Row("5 h", 37), Row("Vecka", 62)), Source("agy", "", "", Row("5 h", 28))]);
        Assert.Equal([false, false, true], gauges.Select(g => g.Highlight));
        Assert.Contains(Loc.Get("roster.best"), gauges[2].Tip);
        Assert.Equal(1, gauges[2].BestOpacity);
        Assert.Equal(0, gauges[0].BestOpacity);
    }

    [Fact]
    public void TheHighlightNeedsAChoiceAndQuotaLeft()
    {
        Assert.DoesNotContain(ModelGauges.Build([Source("claude", "", "", Row("5 h", 37))]), g => g.Highlight);
        Assert.DoesNotContain(ModelGauges.Build([Source("claude", "", "", Row("5 h", 100), Row("Vecka", 100))]), g => g.Highlight);
        // A tie goes to the first in order.
        Assert.Equal([true, false], ModelGauges.Build([Source("claude", "", "", Row("5 h", 20), Row("Vecka", 20))]).Select(g => g.Highlight));
    }

    [Fact]
    public void CreditGaugesAndWindowsOnCreditsAreNoCandidates()
    {
        var onCredits = Row("Vecka", 100, credits: true);
        Assert.True(onCredits.Credits);
        var gauges = ModelGauges.Build(
        [
            new ModelGaugeSource("codex", "", "", [onCredits], [Row("Månad", 5)]),
            Source("claude", "", "", Row("5 h", 40), Row("Vecka", 60)),
        ]);
        Assert.Equal(["codex · Vecka", "codex · Månad", "claude · 5 h", "claude · Vecka"], gauges.Select(g => g.Caption));
        Assert.True(gauges[0].Credits); // the calmer credits style (#293)
        Assert.False(gauges[0].Warn);
        Assert.Equal([false, false, true, false], gauges.Select(g => g.Highlight));
        Assert.Equal(-1, ModelGauges.Highlighted([gauges[0], gauges[1]]));
    }

    [Fact]
    public void TheRowOnlyTakesRoomTheListCanSpare()
    {
        Assert.True(ModelGauges.Fits(room: 500, listNeeds: 300, rowHeight: 70));
        Assert.True(ModelGauges.Fits(room: 400, listNeeds: 900, rowHeight: 70)); // a long list scrolls in at least MinListRoom
        Assert.False(ModelGauges.Fits(room: 260, listNeeds: 900, rowHeight: 70));
        Assert.False(ModelGauges.Fits(room: 200, listNeeds: 160, rowHeight: 70));
        Assert.False(ModelGauges.Fits(room: 500, listNeeds: 100, rowHeight: 0));
    }

    private static MainViewModel Sample(bool show = true)
    {
        var vm = new MainViewModel(new AppConfig
        {
            ShowModelGauges = show,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", SubTabs = [new() { Name = "Review", Llm = "codex" }] },
                new() { Name = "Harbor", Directory = "/srv/harbor", Llm = "agy" },
                new() { Name = "Meadow", Directory = "/srv/meadow", Llm = "aider" },
                new() { Name = "Delta", Directory = "/srv/delta", Llm = "claude" },
            ],
        }) { LimitsClock = () => Now };
        return vm;
    }

    [Fact]
    public void TheMainViewModelShowsEachAccountInUseOnceFromTheTabsReadings()
    {
        var vm = Sample();
        vm.RefreshModelGauges();
        Assert.Empty(vm.ModelGaugeItems); // nothing read: no gauge, never 0 %
        Assert.False(vm.HasModelGauges);

        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["claude · 5 h", "claude · Vecka", "claude · Fable", "codex · 5 h", "codex · Vecka", "agy · 5 h", "agy · Vecka"],
            vm.ModelGaugeItems.Select(g => g.Caption));
        Assert.Equal("agy · 5 h", vm.ModelGaugeItems.Single(g => g.Highlight).Caption);
        Assert.True(vm.ModelGaugeItems.Single(g => g.Caption == "claude · Fable").Warn);
        Assert.True(vm.HasModelGauges);

        vm.ShowModelGauges = false;
        Assert.False(vm.HasModelGauges);
        vm.ShowModelGauges = true;
        Assert.True(vm.HasModelGauges);
    }

    [Fact]
    public void TheSettingIsOnByDefaultAndSaved()
    {
        Assert.True(new AppConfig().ShowModelGauges);
        File.WriteAllText(ConfigStore.PathOnDisk, "{\"MainZoomPercent\": 125}");
        Assert.True(new MainViewModel(ConfigStore.Load()).ShowModelGauges);

        var vm = new MainViewModel(ConfigStore.Load()) { ShowModelGauges = false };
        vm.Save();
        Assert.False(ConfigStore.Load().ShowModelGauges);
        Assert.False(new MainViewModel(ConfigStore.Load()).ShowModelGauges);

        // Another instance's change is taken over like the other settings.
        var mine = new AppConfig();
        Assert.True(ConfigMerge.TakeOthers(mine, new AppConfig(), new AppConfig { ShowModelGauges = false }));
        Assert.False(mine.ShowModelGauges);
    }

    private static (bool Shown, bool Visible, int Count, bool Announced) Layout(double height, bool show = true) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Sample(show);
        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        var window = new MainWindow(vm) { Width = 1100, Height = height };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        try
        {
            var dock = window.GetVisualDescendants().OfType<GaugeDock>().Single();
            var row = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ModelGaugeRow");
            var count = row.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("model-gauge"));
            var announced = Avalonia.Automation.AutomationProperties.GetAccessibilityView(row) != Avalonia.Automation.AccessibilityView.Raw
                && row.IsHitTestVisible;
            return (dock.GaugesShown, row.IsVisible, count, announced);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TheWindowShowsTheRowWhenThereIsRoomAndHidesItWhenShortOrOff()
    {
        var tall = Layout(720);
        Assert.True(tall.Shown);
        Assert.True(tall.Visible);
        Assert.Equal(7, tall.Count);
        Assert.True(tall.Announced);

        var shortWindow = Layout(380);
        Assert.False(shortWindow.Shown); // the tabs keep their room
        Assert.False(shortWindow.Announced); // a clipped row is neither read out nor clickable
        Assert.False(Layout(720, show: false).Visible);
    }
}
