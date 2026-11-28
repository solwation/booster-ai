using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#310: a row shows "Restarting…" from the restart request until the new CLI's cli-start, a failure or the time limit.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class RestartingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-restarting-" + Guid.NewGuid().ToString("N"));
    private readonly List<int> _stopped = [];
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    public RestartingTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private (MainViewModel Vm, TabViewModel Row, TabSession Session) Changed()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5", Directory = "~/atlas", Enabled = true }] })
        {
            StopTabForeground = (pid, _) => { lock (_stopped) _stopped.Add(pid); },
        };
        var row = vm.Tabs[0];
        var session = new TabSession(Path.Combine(_root, "sessions-" + Guid.NewGuid().ToString("N")), DateTime.Now);
        row.LaunchedAs = row.ToConfig(forLaunch: true);
        row.Session = session;
        row.Track = session.NewTrack();
        row.ShellPid = 4_000_100;
        row.SetState(TabState.Running, null, activity: Activity.Idle);
        row.RefreshInputState(TabLog.Parse("1000 start pid=1 starttime=2\n2000 cli-start\n"), null);
        row.Model = "claude-sonnet-5-5";
        Assert.True(row.IsChanged);
        Assert.True(row.CanRestart);
        return (vm, row, session);
    }

    private static string? Next(TabSession session, TabViewModel row)
    {
        var path = Path.Combine(session.Directory, row.TrackId! + ".next");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static TabLog LogAt(long cliStart, bool exited = false) =>
        TabLog.Parse($"1000 start pid=1 starttime=2\n{cliStart} cli-start\n" + (exited ? $"{cliStart + 5} cli-exit rc=0\n" : ""));

    [Fact]
    public void RequestedRestartShowsRestartingWithoutRestartButtons()
    {
        var (vm, row, session) = Changed();
        vm.RestartChanged(row);
        Assert.True(row.Restarting);
        Assert.Equal(Loc.Get("tabstate.restarting"), row.StatusText);
        Assert.Equal(Loc.Get("tabstate.restarting.tip"), row.StatusTip);
        Assert.Contains(row.StatusText, row.StatusActionName);
        Assert.Equal(StatusDotKind.Plain, row.StatusDot);
        Assert.Equal("NeutralStatusBrush", row.StatusBrushKey);
        Assert.False(row.IsStatusError);
        Assert.False(row.CanRestart);
        Assert.False(row.ShowReload);
        Assert.False(row.CanContinueClosed);
        Assert.False(row.CanReloadOrchestra);
        Assert.Equal(0, vm.RestartableCount);
        Assert.NotNull(Next(session, row));
    }

    [Fact]
    public void ASecondRestartIsNotQueued()
    {
        var (vm, row, session) = Changed();
        vm.RestartChanged(row);
        var queued = Next(session, row);
        row.Model = "claude-opus-5-5";
        row.Model = "claude-sonnet-5-5";
        vm.RestartChanged(row);
        vm.Restart(row);
        vm.Restart(row, resume: true);
        Assert.Equal(queued, Next(session, row));
        Assert.True(SpinWait.SpinUntil(() => { lock (_stopped) return _stopped.Count > 0; }, TimeSpan.FromSeconds(10)));
        Thread.Sleep(100);
        lock (_stopped) Assert.Single(_stopped);
    }

    [Fact]
    public void TheNewCliStartEndsItAndTheOldOneDoesNot()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        // The old CLI's own cli-start (2000) is not the new one.
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.Running, LogAt(2000), Now));
        Assert.True(row.Restarting);
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, LogAt(2000, exited: true), Now));
        Assert.True(row.Restarting);
        Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, TabState.Running, LogAt(9000), Now));
        Assert.False(row.Restarting);
        Assert.NotEqual(Loc.Get("tabstate.restarting"), row.StatusText);
        Assert.Equal("", vm.Error.Text);
        row.SetState(TabState.CliExited, 0);
        Assert.True(row.CanRestart);
    }

    [Fact]
    public void ALostTabEndsItWithTheRestartError()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        Assert.Equal(RestartProgress.Failed, vm.AdvanceRestart(row, TabState.Lost, LogAt(2000), Now));
        Assert.False(row.Restarting);
        Assert.Equal(ErrorKind.Restart, vm.Error.Kind);
        Assert.Equal(Loc.Format("err.restartUndelivered", "Atlas"), vm.Error.Text);
    }

    [Fact]
    public void NoCliStartWithinTheLimitEndsItWithTheRestartError()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        var begun = DateTime.UtcNow;
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, LogAt(2000, true), begun.Add(TabViewModel.RestartInPlaceLimit - TimeSpan.FromSeconds(1))));
        Assert.True(row.Restarting);
        Assert.Equal(RestartProgress.TimedOut, vm.AdvanceRestart(row, TabState.CliExited, LogAt(2000, true), begun.Add(TabViewModel.RestartInPlaceLimit + TimeSpan.FromSeconds(1))));
        Assert.False(row.Restarting);
        Assert.Equal(ErrorKind.Restart, vm.Error.Kind);
        Assert.Equal(Loc.Format("err.restartUndelivered", "Atlas"), vm.Error.Text);
        row.SetState(TabState.CliExited, 0);
        Assert.True(row.CanRestart);
    }

    [Fact]
    public void AReopenedTabGetsALongerLimitAndAnyCliStartEndsIt()
    {
        Assert.True(TabViewModel.RestartInPlaceLimit >= TimeSpan.FromSeconds(Launcher.WakeIdleSeconds));
        Assert.True(TabViewModel.RestartReopenLimit > TabStatus.StartTimeout);
        var (vm, row, _) = Changed();
        row.SetState(TabState.Closed, null);
        row.BeginRestart(TabViewModel.RestartReopenLimit, null, Now);
        Assert.False(row.CanRestart);
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.Running, TabLog.Parse("1000 start pid=1 starttime=2\n"), Now.AddSeconds(50)));
        Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, TabState.Running, LogAt(5000), Now.AddSeconds(51)));
        row.BeginRestart(TabViewModel.RestartReopenLimit, null, Now);
        Assert.Equal(RestartProgress.TimedOut, vm.AdvanceRestart(row, TabState.Running, TabLog.Parse("1000 start pid=1 starttime=2\n"), Now.AddSeconds(61)));
    }

    [Fact]
    public void ARestartThatCannotBeQueuedNeverEntersRestarting()
    {
        var (vm, row, _) = Changed();
        row.ShellPid = null;
        vm.RestartChanged(row);
        Assert.False(row.Restarting);
        Assert.Equal(ErrorKind.RestartUnavailable, vm.Error.Kind);
    }

    [Fact]
    public void TheSampleRowIsRestartingAndTheNextOneOffersTheButtons()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [
            new TabConfig { Name = "A", Llm = "claude", Directory = "~/a", Enabled = true },
            new TabConfig { Name = "B", Llm = "codex", Directory = "~/b", Enabled = true }] });
        vm.ShowSampleRestarting();
        Assert.True(vm.Tabs[0].Restarting);
        Assert.False(vm.Tabs[0].ShowReload);
        Assert.False(vm.Tabs[1].Restarting);
        Assert.True(vm.Tabs[1].ShowReload);
    }
}
