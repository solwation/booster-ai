using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#775: the statistics pane's period, filters, expanded filters and chart series are saved in config.json and shared.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class PaneQuotaChoicesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-pane-quota-").FullName;
    private readonly string _language = Loc.Language;

    public PaneQuotaChoicesTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static AppConfig Tabs(AppConfig? cfg = null)
    {
        cfg ??= new AppConfig();
        cfg.Tabs =
        [
            new() { Id = "a", Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
            new() { Id = "b", Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
        ];
        return cfg;
    }

    private static MainViewModel Vm(AppConfig cfg)
    {
        var vm = new MainViewModel(cfg);
        vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Unsupported));
        return vm;
    }

    private static PaneQuotaTrend Trend(List<QuotaTrendTab> tabs, PaneQuotaChoices? choices = null, Action<PaneQuotaChoices>? remember = null) =>
        new(() => tabs, (_, _) => null, (_, _, _) => null, () => DateTimeOffset.UnixEpoch, null, choices, remember);

    private static QuotaTrendTab Tab(string id, string agent = "claude") => new(id, id, agent, "", "", "");

    [Fact]
    public void WithoutSavedChoicesThePaneOpensAsBeforeAndSavesNothing()
    {
        using var vm = Vm(Tabs());
        var quota = vm.OpenPaneStatistics(false).Quota;
        Assert.Null(quota.SelectedSpan.Span);
        Assert.True(quota.Filter.IsAll);
        Assert.False(quota.FiltersOpen);
        Assert.Empty(quota.Series.Hidden);
        Assert.False(File.Exists(ConfigStore.PathOnDisk));
    }

    [Fact]
    public void TheChoicesAreSavedAndReadAgainAfterARestart()
    {
        using (var vm = Vm(Tabs()))
        {
            var quota = vm.OpenPaneStatistics(false).Quota;
            quota.SelectedSpan = quota.Spans.Single(s => s.Span == TimeSpan.FromHours(6));
            quota.FiltersOpen = true;
            quota.SelectedAgent = quota.Agents.Single(a => a.Value == "codex");
            quota.SelectedTab = quota.Tabs.Single(t => t.Value == "b");
            quota.Series.Include(UsageKind.Week, false);
            var saved = ConfigStore.TryRead()!;
            Assert.Equal((6, "codex", (string?)null, "b", true), (saved.PaneQuotaHours, saved.PaneQuotaAgent, saved.PaneQuotaModel, saved.PaneQuotaTab, saved.PaneQuotaFilters));
            Assert.Equal(["Week"], saved.PaneQuotaHiddenSeries);
        }
        using var restarted = Vm(ConfigStore.Load());
        var again = restarted.OpenPaneStatistics(false).Quota;
        Assert.Equal(TimeSpan.FromHours(6), again.SelectedSpan.Span);
        Assert.True(again.FiltersOpen);
        Assert.Equal("codex", again.SelectedAgent.Value);
        Assert.Equal("b", again.SelectedTab.Value);
        Assert.False(again.Series.Includes(UsageKind.Week));
        Assert.True(again.Series.Includes(UsageKind.Session));

        again.Reset();
        Assert.Equal(6, ConfigStore.TryRead()!.PaneQuotaHours);
        Assert.Null(ConfigStore.TryRead()!.PaneQuotaAgent);
        Assert.Null(ConfigStore.TryRead()!.PaneQuotaTab);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "PaneQuotaHours": null, "PaneQuotaAgent": null, "PaneQuotaHiddenSeries": null }""")]
    [InlineData("""{ "PaneQuotaHours": 5, "PaneQuotaAgent": "gone", "PaneQuotaModel": "gone|x", "PaneQuotaTab": "removed", "PaneQuotaHiddenSeries": ["Nope", "42"] }""")]
    public void AnOldOrUnknownChoiceReadsAsTheDefaultWithoutError(string json)
    {
        File.WriteAllText(ConfigStore.PathOnDisk, json);
        using var vm = Vm(Tabs(ConfigStore.Load()));
        var quota = vm.OpenPaneStatistics(false).Quota;
        Assert.Null(quota.SelectedSpan.Span);
        Assert.True(quota.Filter.IsAll);
        Assert.Equal("Alla flikar", quota.SelectedTab.Label);
        Assert.False(quota.FiltersOpen);
        Assert.Empty(quota.Series.Hidden);
    }

    [Fact]
    public void ARememberedTabNotKnownYetShowsAllAndAppliesOnceItAppearsUntilTheUserChooses()
    {
        var tabs = new List<QuotaTrendTab> { Tab("a") };
        var remembered = new List<PaneQuotaChoices>();
        var trend = Trend(tabs, new PaneQuotaChoices(Tab: "b"), remembered.Add);
        Assert.True(trend.Filter.IsAll);
        Assert.Empty(remembered);

        tabs.Add(Tab("b"));
        trend.Refresh();
        Assert.Equal("b", trend.SelectedTab.Value);

        tabs.RemoveAt(1);
        trend.Refresh();
        Assert.True(trend.Filter.IsAll);
        trend.SelectedAgent = trend.Agents[1];
        Assert.Equal(new PaneQuotaChoices(0, "claude", null, null, false), remembered[^1] with { Hidden = null });
        tabs.Add(Tab("b"));
        trend.Refresh();
        Assert.Null(trend.SelectedTab.Value);
    }

    [Fact]
    public void ASamplePaneReadsTheChoicesButNeverSavesThem()
    {
        using var vm = Vm(Tabs(new AppConfig { PaneQuotaHours = 24 }));
        var sample = vm.OpenPaneStatistics(true).Quota;
        Assert.Equal(TimeSpan.FromDays(1), sample.SelectedSpan.Span);
        sample.FiltersOpen = true;
        Assert.False(File.Exists(ConfigStore.PathOnDisk));
    }

    [Fact]
    public void ChoicesAnotherInstanceSavedAreTakenOverBeforeASave()
    {
        var disk = new AppConfig { PaneQuotaHours = 6, PaneQuotaAgent = "codex", PaneQuotaModel = "codex|", PaneQuotaTab = "b", PaneQuotaFilters = true, PaneQuotaHiddenSeries = ["Week"] };
        var mine = new AppConfig();
        Assert.True(ConfigMerge.TakeOthers(mine, new AppConfig(), disk));
        Assert.Equal((6, "codex", "codex|", "b", true), (mine.PaneQuotaHours, mine.PaneQuotaAgent, mine.PaneQuotaModel, mine.PaneQuotaTab, mine.PaneQuotaFilters));
        Assert.Equal(["Week"], mine.PaneQuotaHiddenSeries);
    }

    [Fact]
    public void TwoPanesShareTheExpandedFiltersAndTheChartSeries() => UiSession.Run(() =>
    {
        using var vm = Vm(Tabs(new AppConfig { PaneQuotaHiddenSeries = ["Week"] }));
        var now = vm.LimitsClock().ToUnixTimeSeconds();
        vm.UsageHistory.Set("claude", "", new UsageSeries
        {
            Samples = [new(now - 1800, 10, now + 3600, 5, now + 86400), new(now - 600, 20, now + 3600, 6, now + 86400)],
        });
        var statistics = vm.OpenPaneStatistics(false);
        statistics.Quota.Refresh();
        Window Show(out QuotaHistoryChart chart, out ToggleButton filters)
        {
            var view = new PaneStatisticsView { DataContext = statistics };
            var window = new Window { Content = view, Width = 900, Height = 700 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            chart = view.FindControl<QuotaHistoryChart>("QuotaChart")!;
            filters = view.FindControl<ToggleButton>("Filters")!;
            return window;
        }
        var first = Show(out var firstChart, out var firstFilters);
        var second = Show(out var secondChart, out var secondFilters);
        try
        {
            static QuotaSeriesChoice Choice(QuotaHistoryChart chart, UsageKind kind) =>
                chart.FindControl<ItemsControl>("SeriesChoices")!.Items.OfType<QuotaSeriesChoice>().Single(c => c.Kind == kind);
            Assert.NotNull(statistics.Quota.Chart);
            Assert.False(Choice(firstChart, UsageKind.Week).Included);
            Assert.True(Choice(firstChart, UsageKind.Session).Included);

            Choice(firstChart, UsageKind.Session).Included = false;
            Choice(firstChart, UsageKind.Week).Included = true;
            Assert.False(Choice(secondChart, UsageKind.Session).Included);
            Assert.True(Choice(secondChart, UsageKind.Week).Included);
            Assert.Equal(["Session"], ConfigStore.TryRead()!.PaneQuotaHiddenSeries);

            Assert.False(secondFilters.IsChecked);
            firstFilters.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(statistics.Quota.FiltersOpen);
            Assert.True(secondFilters.IsChecked);
            Assert.True(ConfigStore.TryRead()!.PaneQuotaFilters);
        }
        finally
        {
            first.Close();
            second.Close();
            statistics.Release();
        }
    });
}
