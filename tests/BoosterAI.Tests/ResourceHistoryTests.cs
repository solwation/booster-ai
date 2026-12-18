using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class ResourceHistoryTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private const long GiB = 1L << 30;

    [Fact]
    public void BarsUseTheHighestReadingInTheirTimeIntervalAndLeaveMissingIntervalsEmpty()
    {
        var history = new ResourceHistory();
        history.Add(new(Now.AddMinutes(-3), 9, 8 * GiB, new(0.9, false)));
        history.Add(new(Now.AddSeconds(-5), 1.2, 3 * GiB, new(0.6, false)));
        history.Add(new(Now.AddSeconds(-4.5), 2.8, 2 * GiB, null));
        history.Add(new(Now, 0, GiB, new(0, false)));

        var charts = ResourceHistory.Build(history, Now, TimeSpan.FromMinutes(1));
        var (cpu, memory, gpu) = (charts[0], charts[1], charts[2]);
        Assert.Equal(Now.AddMinutes(-1), cpu.Start);
        Assert.Equal(Now, cpu.End);
        Assert.Equal(new double?[] { null, null, 280, null, 0 }, cpu.Peaks.TakeLast(5));
        Assert.Equal(new double?[] { null, null, 3, null, 1 }, memory.Peaks.TakeLast(5));
        Assert.Equal(new double?[] { null, null, 60, null, 0 }, gpu.Peaks.TakeLast(5));
        Assert.Equal(300, cpu.Scale);
        Assert.Equal(900, ResourceHistory.Build(history, Now, TimeSpan.FromMinutes(5))[0].Peaks.Max());
    }

    [Fact]
    public void TheRetentionRemovesReadingsOlderThanThreeHours()
    {
        var history = new ResourceHistory();
        history.Add(new(Now.AddMinutes(-181), 10, 10 * GiB, null));
        history.Add(new(Now.AddMinutes(-178), 5, 5 * GiB, null));
        history.Add(new(Now.AddMinutes(-28), 2, 2 * GiB, null));
        Assert.Equal(TimeSpan.FromHours(3), ResourceHistory.Retention);
        var retained = ResourceHistory.Build(history, Now, ResourceHistory.Retention);
        Assert.Equal(500, retained[0].Peaks.Max());
        Assert.Equal(5, retained[1].Peaks.Max());
        Assert.Equal((1, 1), history.Count);
        Assert.Equal(200, ResourceHistory.Build(history, Now.AddMinutes(4), ResourceHistory.Retention)[0].Peaks.Max());
        Assert.Equal((0, 1), history.Count);
        Assert.All(ResourceHistory.Build(history, Now.AddMinutes(153), ResourceHistory.Retention), chart => Assert.False(chart.HasReadings));
        Assert.Equal((0, 0), history.Count);
    }

    [Fact]
    public void ReadingsOlderThanHalfAnHourKeepTheirPeaksAndGaps()
    {
        var history = new ResourceHistory();
        // Three readings in one 20 s slot two hours ago, each value peaking at a different one; the GPU's own and WSL's apart.
        var slot = new DateTime(Now.AddHours(-2).Ticks / ResourceHistory.FoldWidth.Ticks * ResourceHistory.FoldWidth.Ticks, DateTimeKind.Utc);
        history.Add(new(slot.AddSeconds(2), 3, 1 * GiB, new(0.2, false)));
        history.Add(new(slot.AddSeconds(4), 0.5, 6 * GiB, new(0.9, true)));
        history.Add(new(slot.AddSeconds(6), 1, 2 * GiB, null));
        // A run an hour later after a pause, then the recent readings.
        history.Add(new(Now.AddMinutes(-60), 0.4, 3 * GiB, null));
        history.Add(new(Now.AddMinutes(-5), 0.1, 1 * GiB, new(0.1, false)));
        history.Add(new(Now, 0.2, 1 * GiB, null));
        Assert.Equal((2, 2), history.Count);
        Assert.Equal(2, history.Recent(Now, ResourceHistory.Retention).Count);

        var charts = ResourceHistory.Build(history, Now, TimeSpan.FromHours(3), expectWholeWsl: true);
        var (cpu, memory, gpu, wsl) = (charts[0], charts[1], charts[2], charts[3]);
        var twoHoursAgo = (int)((slot.AddSeconds(6) - Now.AddHours(-3)).Ticks * ResourceHistory.BucketCount / TimeSpan.FromHours(3).Ticks);
        Assert.Equal(300, cpu.Peaks[twoHoursAgo]);
        Assert.Equal(6, memory.Peaks[twoHoursAgo]);
        Assert.Equal(20, gpu.Peaks[twoHoursAgo]);
        Assert.Equal(90, wsl.Peaks[twoHoursAgo]);
        // Every 6-minute bar between the slot and the run an hour ago stays empty.
        Assert.All(cpu.Peaks.Skip(twoHoursAgo + 1).Take(8), Assert.Null);
        Assert.Equal(40, cpu.Peaks[19]);
        Assert.All(cpu.Peaks.Skip(20).Take(9), Assert.Null);
        Assert.Equal(20, cpu.Peaks[^1]);
        Assert.Equal(10, gpu.Peaks[^1]);
        // The last hour starts with the reading an hour ago left out, as the intervals are open on the left.
        Assert.Equal(20, ResourceHistory.Build(history, Now, TimeSpan.FromHours(1))[0].Peaks.Max());
    }

    [Fact]
    public void ATabKeepsABoundedNumberOfReadings()
    {
        var history = new ResourceHistory();
        // A reading every second for four hours, twice the poll's pace: the raw readings and the folded slots each stop at their cap.
        var start = Now.AddHours(-4);
        for (var i = 0; i <= 4 * 3600; i++) history.Add(new(start.AddSeconds(i), i % 97 / 10.0, GiB, null));
        var (raw, folded) = history.Count;
        Assert.Equal(ResourceHistory.Capacity, raw);
        Assert.True(folded <= ResourceHistory.FoldCapacity, $"{folded} slots");
        Assert.True(ResourceHistory.FoldCapacity < 600);
        // The cap folds the oldest raw readings instead of losing them, so no bar is lost.
        var charts = ResourceHistory.Build(history, Now, ResourceHistory.Retention);
        Assert.All(charts[0].Peaks, peak => Assert.Equal(960, peak));
    }

    [Fact]
    public void WslUsesTheMeasuredWholeWslShareAndKeepsItSeparateFromProcessTreeReadings()
    {
        using var main = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas" }] });
        var tab = main.Tabs[0];
        var before = Now.AddSeconds(-12);
        tab.ApplyResourcePoll(new(0.2, "node", 0.2, GiB, new(0.4, false)), null, before, before);
        var restartingAt = Now.AddSeconds(-6);
        tab.BeginRestart(TimeSpan.FromSeconds(10), 101, restartingAt);
        tab.ApplyResourcePoll(new(9, "node", 9, 8 * GiB, null), null, restartingAt, restartingAt);
        tab.EndRestart();
        tab.ApplyResourcePoll(new(0.2, "node", 0.2, GiB, new(0, true)), new(0.75, true), Now, Now);

        var charts = ResourceHistory.Build(tab.ResourceHistory, Now, TimeSpan.FromMinutes(1));
        Assert.Collection(charts, chart => Assert.Equal("cpu", chart.Key), chart => Assert.Equal("memory", chart.Key),
            chart => { Assert.Equal("gpu", chart.Key); Assert.Equal(40, chart.Peaks.Max()); },
            chart => { Assert.Equal("wsl", chart.Key); Assert.Equal(75, chart.Peaks[^1]); });
        Assert.Null(charts[0].Peaks[^4]);
        Assert.Null(charts[2].Peaks[^1]);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task TheRealPollKeepsHistoryWhenTheDetailViewHasNeverBeenOpened()
    {
        var root = Directory.CreateTempSubdirectory("bs-resource-history").FullName;
        ConfigStore.UseFile(Path.Combine(root, "config.json"));
        try
        {
            using var main = new MainViewModel(new AppConfig
            {
                Notifications = false,
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }],
            });
            var tab = main.Tabs[0];
            var session = new TabSession(Path.Combine(root, "sessions"), DateTime.Now);
            tab.Session = session;
            var track = session.NewTrack();
            Assert.NotNull(track);
            tab.Track = track;
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.LaunchedAt = DateTime.UtcNow;
            var pid = Environment.ProcessId;
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
            File.WriteAllText(Path.Combine(session.Directory, track.Id + ".log"), $"1 start pid={pid} starttime={start}\n2 cli-start\n3 idle\n");

            main.Poll();
            await main.PollTask;
            Assert.Null(tab.ResourceHistory);
            // Wait for the proc clock to advance. The current test process stands in for the tab's shell.
            await Task.Delay(30);
            main.Poll();
            await main.PollTask;

            using var view = new UsageDetailViewModel(main, tab, showResourceHistory: true);
            Assert.True(view.ResourceCharts[0].HasReadings);
            Assert.True(view.ResourceCharts[1].Peaks.Max() > 0);
        }
        finally { TestFolder.Delete(root); }
    }
}
