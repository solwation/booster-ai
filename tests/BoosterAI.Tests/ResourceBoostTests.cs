using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Confirmed boost metadata must not change measurements or invent activity where metadata is absent.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ResourceBoostTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("bs-resource-boost-").FullName;
    private readonly string _language = Loc.Language;
    public ResourceBoostTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }

    [Fact]
    public void MultipleAndOngoingPeriodsPreserveEveryPeakScaleAndUnknownReading()
    {
        var history = new ResourceHistory();
        history.Add(new(Now.AddSeconds(-58), 0.1, 1L << 30, null));
        history.Add(new(Now.AddSeconds(-17), 3.1, 3L << 30, new(0.7, false)));
        history.Add(new(Now, 0, 2L << 30, null));
        var before = ResourceHistory.Build(history, Now, TimeSpan.FromMinutes(1));
        Assert.All(before, chart => Assert.Empty(chart.BoostPeriods));
        history.SetBoosted(true, Now.AddSeconds(-50));
        history.SetBoosted(true, Now.AddSeconds(-45)); // idempotent, not a second start
        history.SetBoosted(false, Now.AddSeconds(-32));
        history.SetBoosted(false, Now.AddSeconds(-30));
        history.SetBoosted(true, Now.AddSeconds(-10));
        var after = ResourceHistory.Build(history, Now, TimeSpan.FromMinutes(1));
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Peaks, after[i].Peaks);
            Assert.Equal(before[i].Scale, after[i].Scale);
            Assert.Equal(before[i].Start, after[i].Start);
            Assert.Equal(before[i].End, after[i].End);
            Assert.Equal(new BoostPeriod[] { new(Now.AddSeconds(-50), Now.AddSeconds(-32)), new(Now.AddSeconds(-10), null) }, after[i].BoostPeriods);
        }
        Assert.Null(after[2].Peaks[^1]); // boost does not manufacture a GPU reading
    }

    [Fact]
    public void AStopAfterTheLatestReadingDoesNotEraseThatReadingsConfirmedBoost()
    {
        var history = new ResourceHistory();
        history.SetBoosted(true, Now.AddSeconds(-50));
        history.SetBoosted(false, Now.AddSeconds(-1));
        var measuredAt = Now.AddSeconds(-2);
        var periods = history.Boosts(measuredAt, TimeSpan.FromMinutes(1));
        var period = Assert.Single(periods);
        Assert.Equal(Now.AddSeconds(-1), period.End);
        Assert.True(period.Contains(measuredAt));
        Assert.False(period.Contains(Now));
        // The metadata keeps the actual stop; the drawn band still ends at the plot boundary.
        Assert.Equal(measuredAt, Assert.Single(BoostPeriod.Clip(periods, Now.AddMinutes(-1), measuredAt)).End);
    }

    [Fact]
    public void PeriodsFollowWindowClippingRetentionAndTheHardCap()
    {
        var history = new ResourceHistory();
        // #659: boost periods are kept as long as the readings, three hours.
        history.SetBoosted(true, Now.AddMinutes(-190));
        history.SetBoosted(false, Now.AddMinutes(-185));
        history.SetBoosted(true, Now.AddMinutes(-182));
        Assert.Equal(new BoostPeriod(Now.AddHours(-3), null), Assert.Single(history.Boosts(Now, ResourceHistory.Retention)));
        Assert.Equal(new BoostPeriod(Now.AddMinutes(-1), null), Assert.Single(history.Boosts(Now, TimeSpan.FromMinutes(1))));
        history.SetBoosted(false, Now.AddSeconds(1));
        Assert.Single(history.Boosts(Now.AddMinutes(179), ResourceHistory.Retention));
        Assert.Empty(history.Boosts(Now.AddMinutes(181), ResourceHistory.Retention));

        for (var i = 0; i <= ResourceHistory.Capacity; i++)
        {
            history.SetBoosted(true, Now.AddMilliseconds(i * 2));
            history.SetBoosted(false, Now.AddMilliseconds(i * 2 + 1));
        }
        var bounded = history.Boosts(Now.AddSeconds(5), ResourceHistory.Retention);
        Assert.Equal(ResourceHistory.Capacity, bounded.Count);
        Assert.Equal(Now.AddMilliseconds(2), bounded[0].Start);
    }

    [Fact]
    public void HistoryIsTabLocalAndSurvivesRestartWithoutInventingAnOffOnTransition()
    {
        using var main = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }, new() { Name = "Boreal" }] });
        var tab = main.Tabs[0];
        tab.SetBoosted(true, Now.AddSeconds(-50));
        tab.BeginRestart(TimeSpan.FromSeconds(45), 1, Now.AddSeconds(-40));
        tab.EndRestart(); // the same confirmed priority can survive an in-place CLI restart
        tab.SetBoosted(true, Now.AddSeconds(-30));
        Assert.Equal(new BoostPeriod(Now.AddSeconds(-50), null), Assert.Single(tab.ResourceHistory!.Boosts(Now, TimeSpan.FromMinutes(1))));
        tab.SetBoosted(false, Now.AddSeconds(-20)); // old shell stopped
        tab.SetBoosted(true, Now.AddSeconds(-5)); // replacement shell's priority confirmed
        var periods = tab.ResourceHistory.Boosts(Now, TimeSpan.FromMinutes(1));
        Assert.Equal(2, periods.Count);
        Assert.Equal(Now.AddSeconds(-20), periods[0].End);
        Assert.Equal(Now.AddSeconds(-5), periods[1].Start);
        Assert.All(ResourceHistory.Build(main.Tabs[1].ResourceHistory, Now, TimeSpan.FromMinutes(1)), c => Assert.Empty(c.BoostPeriods));
    }

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void HoverReportsExactOverlapAndDoesNotCallAMissingValueZero(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        var period = new BoostPeriod(Now.AddSeconds(-14), Now.AddSeconds(-7));
        var data = new ResourceHistogramData(Now.AddSeconds(-30), Now, [2, null, 0], "cpu", "ResourceCpuBrush", 50, "%") { BoostPeriods = [period] };
        Assert.Equal("", ResourceHistogram.BoostText(data, 0));
        Assert.Equal(ChartHover.Clock(period.Start) + "–" + ChartHover.Clock(Now.AddSeconds(-10)), ResourceHistogram.BoostText(data, 1));
        var histogram = new ResourceHistogram { Data = data };
        histogram.SetHover(0.5);
        Assert.Contains(ChartHover.NoReading, histogram.HoverText);
        Assert.Contains(Loc.Get("resource.boost.label"), histogram.HoverText);
        Assert.Contains(Loc.Get("resource.boost.legend"), data.AccessibleName);
        var spark = new Sparkline { Values = [0.2, null, 0], Readings = [new(Now.AddSeconds(-20), "20%"), new(Now.AddSeconds(-12), ""), new(Now, "0%")], BoostPeriods = [period] };
        Assert.DoesNotContain(Loc.Get("resource.boost.active"), spark.Label(0));
        Assert.Contains(Loc.Get("resource.boost.active"), spark.Label(1));
        Assert.Contains(ChartHover.NoReading, spark.Label(1));
        Assert.DoesNotContain(Loc.Get("resource.boost.active"), spark.Label(2));
        spark.BoostPeriods = [];
        Assert.DoesNotContain(Loc.Get("resource.boost.active"), spark.Label(1));
    });

    [Fact]
    public void IrregularPollsAndBandsShareTheActualTimeAxisWhileLegacyValuesKeepTheirLayout() => UiSession.Run(() =>
    {
        var spark = new Sparkline { Values = [0.2, 0.4, 0.6], Readings = [new(Now.AddSeconds(-10), "20%"), new(Now.AddSeconds(-9), "40%"), new(Now, "60%")] };
        spark.Measure(new(892, 32)); spark.Arrange(new Rect(0, 0, 892, 32));
        var left = spark.ReadingX(0); var right = spark.ReadingX(2);
        Assert.Equal(0.1, (spark.ReadingX(1) - left) / (right - left), 8);
        Assert.Equal(spark.ReadingX(1), BoostTimeline.X(Now.AddSeconds(-9), Now.AddSeconds(-10), Now, new(left, 2, right - left, 28)), 8);
        spark.Readings = null;
        Assert.Equal((left + right) / 2, spark.ReadingX(1), 8);
    });

    [Theory]
    [InlineData("sv", 1000)][InlineData("en", 1000)][InlineData("sv", 844)][InlineData("en", 844)]
    public void BothPerformanceViewsUseTheSamePeriodsAndKeepALegend(string language, int width) => UiSession.Run(() =>
    {
        Loc.Use(language);
        using var main = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5" }] });
        var tab = main.Tabs[0];
        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        using var model = new UsageDetailViewModel(main, tab, showResourceHistory: true) { Cores = 8, MemoryScaleInfo = new(32L << 30, ResourceGauges.MemorySource.Machine) };
        _ = model.Gauges;
        var now = DateTime.UtcNow;
        // Ninety synthetic polls replace the initial unknown slot; no process priorities or host telemetry are touched.
        for (var i = 0; i < 90; i++)
        {
            var at = now.AddSeconds(-3 * (89 - i));
            if (i is 14 or 56 or 80) tab.SetBoosted(true, at);
            if (i is 35 or 70) tab.SetBoosted(false, at);
            var cpu = 0.5 + 2.8 * Math.Pow(Math.Sin(i / 7.0), 2);
            var memory = (long)((2.5 + i * 0.02 + 0.2 * Math.Sin(i / 9.0)) * (1L << 30));
            GpuReading? gpu = i is >= 63 and <= 72 ? null : new(0.1 + 0.55 * Math.Pow(Math.Sin(i / 8.0), 2), false);
            tab.ApplyResourcePoll(new(cpu, "compiler", cpu * 0.3, memory, gpu), null, at, at);
        }
        model.SelectedResourceSpan = model.ResourceSpans[1];
        var view = new UsageDetailView { DataContext = model, Margin = new Thickness(18) };
        var window = new Window { Width = width, Height = 1080, Content = view };
        window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            var sparks = view.GetVisualDescendants().OfType<Sparkline>().ToArray();
            var histograms = view.GetVisualDescendants().OfType<ResourceHistogram>().ToArray();
            Assert.Equal(3, sparks.Length);
            // Windows retains its separate whole-WSL GPU chart even when this synthetic history has only per-tab GPU readings.
            Assert.Equal(OperatingSystem.IsWindows() ? ["cpu", "memory", "gpu", "wsl"] : new[] { "cpu", "memory", "gpu" },
                histograms.Select(histogram => histogram.Data!.Key));
            if (OperatingSystem.IsWindows()) Assert.False(histograms[^1].Data!.HasReadings);
            Assert.All(sparks, spark => { Assert.Equal(3, spark.BoostPeriods.Count); Assert.Equal(90, spark.Values!.Count); });
            Assert.All(histograms, histogram => Assert.Equal(3, histogram.Data!.BoostPeriods.Count));
            Assert.Equal(2, view.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == Loc.Get("resource.boost.legend")));
            Save(window, $"boost-history-{language}-{width}.png");
            histograms[0].SetHover(1.0);
            Save(window, $"boost-hover-{language}-{width}.png");
            sparks[0].SetHover(0.9);
            Save(window, $"boost-spark-hover-{language}-{width}.png");
            // Stopping boost refreshes existing views immediately, without adding or changing any measured values.
            var values = model.Gauges.Select(g => g.History).ToArray();
            tab.SetBoosted(false, DateTime.UtcNow);
            Assert.All(model.Gauges, gauge => Assert.NotNull(gauge.BoostPeriods[^1].End));
            for (var i = 0; i < 3; i++) Assert.Same(values[i], model.Gauges[i].History);
        }
        finally { window.Close(); }
    });

    private static void Save(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        if (Environment.GetEnvironmentVariable("BOOSTERAI_BOOST_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(directory, name));
    }
}
