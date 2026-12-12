using System.ComponentModel;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#498: a status poll refreshes the list-wide state (order, Start, Close all, restart) only when something it reads changed.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class PollRefreshTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-pollrefresh-" + Guid.NewGuid().ToString("N"));

    public PollRefreshTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private (MainViewModel Vm, TabSession Session) RunningTabs()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [
            new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true },
            new() { Name = "Cirrus", Directory = "/srv/cirrus", Enabled = true }] });
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        // The test process stands in for the live shells: nothing is started, and nothing is written to it.
        var pid = Environment.ProcessId;
        var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
        foreach (var row in vm.Tabs)
        {
            row.Session = session;
            row.Track = session.NewTrack()!;
            row.LaunchedAs = row.ToConfig(forLaunch: true);
            row.LaunchedAt = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(session.Directory, row.Track.Id + ".log"), $"1 start pid={pid} starttime={start}\n2 cli-start\n");
            row.SetState(TabState.Running, null);
        }
        return (vm, session);
    }

    private static List<string> Count(INotifyPropertyChanged source, params string[] names)
    {
        var raised = new List<string>();
        source.PropertyChanged += (_, e) => { if (names.Contains(e.PropertyName)) raised.Add(e.PropertyName!); };
        return raised;
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task AnIdlePollRaisesNoListWideProperty()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, _) = RunningTabs();
        async Task Poll() { vm.Poll(); await vm.PollTask; }
        await Poll();
        await Poll();

        var main = Count(vm, nameof(MainViewModel.LaunchLabel), nameof(MainViewModel.CanLaunch), nameof(MainViewModel.LaunchTip),
            nameof(MainViewModel.CanCloseAll), nameof(MainViewModel.CloseAllTip), nameof(MainViewModel.EnabledCount), nameof(MainViewModel.HasTabs));
        var rows = vm.Tabs.Select(t => Count(t, nameof(TabViewModel.CanMoveUp), nameof(TabViewModel.CanMoveDown), nameof(TabViewModel.InGroup),
            nameof(TabViewModel.GroupBottom), nameof(TabViewModel.OnCard))).ToList();
        await Poll();
        await Poll();

        Assert.Empty(main);
        Assert.All(rows, Assert.Empty);
        Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task APollThatClosesATabStillRefreshesStartAndTheRows()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, session) = RunningTabs();
        async Task Poll() { vm.Poll(); await vm.PollTask; }
        await Poll();
        await Poll();
        Assert.Equal(0, vm.ToStartCount);
        var allRunning = vm.LaunchLabel;

        var main = Count(vm, nameof(MainViewModel.LaunchLabel), nameof(MainViewModel.CanLaunch), nameof(MainViewModel.CanCloseAll),
            nameof(MainViewModel.RestartableCount));
        var rows = vm.Tabs.Select(t => Count(t, nameof(TabViewModel.CanMoveUp), nameof(TabViewModel.CanRestart))).ToList();
        File.AppendAllText(Path.Combine(session.Directory, vm.Tabs[0].TrackId + ".log"), "3 exit\n");
        await Poll();

        Assert.False(vm.Tabs[0].IsAlive);
        Assert.Equal(1, vm.ToStartCount);
        Assert.True(vm.CanLaunch);
        Assert.NotEqual(allRunning, vm.LaunchLabel);
        foreach (var name in new[] { nameof(MainViewModel.LaunchLabel), nameof(MainViewModel.CanLaunch), nameof(MainViewModel.CanCloseAll), nameof(MainViewModel.RestartableCount) })
            Assert.Contains(name, main);
        Assert.All(rows, r => Assert.Contains(nameof(TabViewModel.CanMoveUp), r));
        Assert.Contains(nameof(TabViewModel.CanRestart), rows[0]);

        // The next poll sees nothing new again.
        main.Clear();
        foreach (var r in rows) r.Clear();
        await Poll();
        Assert.DoesNotContain(nameof(MainViewModel.LaunchLabel), main);
        Assert.All(rows, r => Assert.DoesNotContain(nameof(TabViewModel.CanMoveUp), r));
    }

    [Fact]
    public void AChangeOutsideThePollIsRefreshedByTheNextPoll()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] });
        vm.TabsChanged();
        var raised = Count(vm, nameof(MainViewModel.LaunchLabel));
        vm.TabsChangedIfNeeded();
        Assert.Empty(raised);

        // A launch path that sets the row's launch without a refresh of its own: the poll's refresh still sees it.
        vm.Tabs[0].LaunchedAs = vm.Tabs[0].ToConfig(forLaunch: true);
        vm.TabsChangedIfNeeded();
        Assert.Single(raised);
        vm.TabsChangedIfNeeded();
        Assert.Single(raised);
    }
}
