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
    public void TheRetentionAndHardCapRemoveOldReadings()
    {
        var history = new ResourceHistory();
        history.Add(new(Now.AddMinutes(-31), 10, 10 * GiB, null));
        history.Add(new(Now.AddMinutes(-28), 5, 5 * GiB, null));
        var retained = ResourceHistory.Build(history, Now, ResourceHistory.Retention);
        Assert.Equal(500, retained[0].Peaks.Max());

        for (var i = 0; i < ResourceHistory.Capacity; i++)
            history.Add(new(Now.AddSeconds(-2).AddTicks(i), 0.5, 1 * GiB, null));
        Assert.Equal(50, ResourceHistory.Build(history, Now, ResourceHistory.Retention)[0].Peaks.Max());
        Assert.All(ResourceHistory.Build(history, Now.AddMinutes(31), ResourceHistory.Retention), chart => Assert.False(chart.HasReadings));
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
