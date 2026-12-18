using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#658: each chart's last chosen range is saved in config.json and shared by every tab, also after a restart.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ChartSpanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-chart-spans-").FullName;

    public ChartSpanTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => TestFolder.Delete(_root);

    private static MainViewModel Main(AppConfig? cfg = null)
    {
        var vm = new MainViewModel(cfg ?? new AppConfig { Tabs = [new() { Id = "a", Name = "Atlas" }, new() { Id = "b", Name = "Boreal" }] });
        vm.ReadTokenStatistics = (_, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Unsupported));
        return vm;
    }

    private static AccountStatisticsViewModel Statistics(MainViewModel vm, bool sample = false) =>
        vm.AccountStatistics(new ModelGaugeBox("codex", "", "", []), sample);

    [Fact]
    public void WithoutASavedChoiceTheChartsStartAsBefore()
    {
        using var vm = Main();
        using var resources = new UsageDetailViewModel(vm, vm.Tabs[0], showResourceHistory: true);
        using var usage = new UsageDetailViewModel(vm, vm.Tabs[0]);
        Assert.Equal(TimeSpan.FromMinutes(5), resources.SelectedResourceSpan.Span);
        Assert.Null(usage.SelectedSpan.Span);
        Assert.Equal(7, Statistics(vm).SelectedPeriod.Days);
        Assert.Equal(5, vm.Tabs[0].ResourceHistoryMinutes);
        Assert.False(File.Exists(ConfigStore.PathOnDisk));
    }

    [Fact]
    public void TheResourceRangeIsSavedAndSharedByEveryTab()
    {
        using (var vm = Main())
        {
            using (var first = new UsageDetailViewModel(vm, vm.Tabs[0], showResourceHistory: true))
                first.SelectedResourceSpan = first.ResourceSpans.Single(s => s.Span == TimeSpan.FromMinutes(30));
            Assert.Equal(30, ConfigStore.TryRead()!.ResourceHistoryMinutes);
            using var second = new UsageDetailViewModel(vm, vm.Tabs[1], showResourceHistory: true);
            Assert.Equal(TimeSpan.FromMinutes(30), second.SelectedResourceSpan.Span);
            Assert.Equal(30, vm.Tabs[1].ResourceHistoryMinutes);
        }
        using var restarted = Main(ConfigStore.Load());
        using var again = new UsageDetailViewModel(restarted, restarted.Tabs[1], showResourceHistory: true);
        Assert.Equal(TimeSpan.FromMinutes(30), again.SelectedResourceSpan.Span);
    }

    [Fact]
    public void TheUsagePeriodIsSavedAndSharedByEveryTab()
    {
        using (var vm = Main())
        {
            using (var first = new UsageDetailViewModel(vm, vm.Tabs[0]))
                first.SelectedSpan = first.Spans.Single(s => s.Span == TimeSpan.FromHours(72));
            Assert.Equal(72, ConfigStore.TryRead()!.UsageChartHours);
            using var second = new UsageDetailViewModel(vm, vm.Tabs[1]);
            Assert.Equal(TimeSpan.FromHours(72), second.SelectedSpan.Span);
            // Back to the fitted range ("Anpassad") is a choice of its own.
            second.SelectedSpan = second.Spans[0];
            Assert.Equal(0, ConfigStore.TryRead()!.UsageChartHours);
            second.SelectedSpan = second.Spans[^1];
        }
        using var restarted = Main(ConfigStore.Load());
        using var again = new UsageDetailViewModel(restarted, restarted.Tabs[0]);
        Assert.Equal(TimeSpan.FromHours(336), again.SelectedSpan.Span);
    }

    [Fact]
    public void TheStatisticsPeriodIsSavedAndSharedByEveryAccountAndTab()
    {
        using (var vm = Main())
        {
            var page = Statistics(vm);
            page.SelectedPeriod = page.Periods.Single(p => p.IsToday);
            Assert.Equal(0, ConfigStore.TryRead()!.StatisticsPeriodDays);
            Assert.True(vm.AccountStatistics(new ModelGaugeBox("claude", "", "", [])).SelectedPeriod.IsToday);
            Assert.True(page.ForModel("gpt-5.4").SelectedPeriod.IsToday);
        }
        using var restarted = Main(ConfigStore.Load());
        Assert.True(Statistics(restarted).SelectedPeriod.IsToday);
    }

    [Fact]
    public void ASampleForAScreenshotSavesNothing()
    {
        using var vm = Main();
        var page = Statistics(vm, sample: true);
        page.SelectedPeriod = page.Periods.Single(p => p.Days == 14);
        using var usage = new UsageDetailViewModel(vm, vm.Tabs[0], sample: true);
        usage.SelectedSpan = usage.Spans[^1];
        using var resources = new UsageDetailViewModel(vm, vm.Tabs[0], showResourceHistory: true, sample: true);
        resources.SelectedResourceSpan = resources.ResourceSpans[^1];
        Assert.False(File.Exists(ConfigStore.PathOnDisk));
        Assert.Equal(7, Statistics(vm).SelectedPeriod.Days);
    }

    [Fact]
    public void ChoosingTheSameRangeAgainDoesNotSave()
    {
        using var vm = Main();
        using var resources = new UsageDetailViewModel(vm, vm.Tabs[0], showResourceHistory: true);
        resources.SelectedResourceSpan = resources.ResourceSpans.Single(s => s.Span == TimeSpan.FromMinutes(1));
        var written = File.GetLastWriteTimeUtc(ConfigStore.PathOnDisk);
        File.SetLastWriteTimeUtc(ConfigStore.PathOnDisk, written.AddHours(-1));
        vm.RememberResourceHistoryMinutes(1);
        Assert.Equal(written.AddHours(-1), File.GetLastWriteTimeUtc(ConfigStore.PathOnDisk));
    }

    [Theory]
    [InlineData("""{ "ResourceHistoryMinutes": 7, "UsageChartHours": 5, "StatisticsPeriodDays": 30 }""")]
    [InlineData("""{ "ResourceHistoryMinutes": -1, "UsageChartHours": -24, "StatisticsPeriodDays": -7 }""")]
    [InlineData("""{ "ResourceHistoryMinutes": null, "UsageChartHours": null, "StatisticsPeriodDays": null }""")]
    [InlineData("{}")]
    public void AnUnknownSavedRangeReadsAsTheDefault(string json)
    {
        File.WriteAllText(ConfigStore.PathOnDisk, json);
        var cfg = ConfigStore.Load();
        cfg.Tabs = [new() { Id = "a", Name = "Atlas" }];
        using var vm = Main(cfg);
        using var resources = new UsageDetailViewModel(vm, vm.Tabs[0], showResourceHistory: true);
        using var usage = new UsageDetailViewModel(vm, vm.Tabs[0]);
        Assert.Equal(TimeSpan.FromMinutes(5), resources.SelectedResourceSpan.Span);
        Assert.Null(usage.SelectedSpan.Span);
        Assert.Equal(7, Statistics(vm).SelectedPeriod.Days);
        Assert.Equal(5, vm.ResourceHistoryMinutes);
    }

    [Fact]
    public void ARangeAnotherInstanceSavedIsTakenOverBeforeASave()
    {
        var baseline = new AppConfig();
        var disk = new AppConfig { ResourceHistoryMinutes = 30, UsageChartHours = 24, StatisticsPeriodDays = 14 };
        var mine = new AppConfig();
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));
        Assert.Equal((30, 24, 14), (mine.ResourceHistoryMinutes, mine.UsageChartHours, mine.StatisticsPeriodDays));
    }
}
