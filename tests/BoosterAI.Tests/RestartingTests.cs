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

    public void Dispose() => TestFolder.Delete(_root);

    /// <summary>#619: a wait for idle was never saved, and an older config that names one restarts nothing and shows no wait.</summary>
    [Fact]
    public void AnOldSavedPendingRestartIsIgnoredAndNothingRestarts()
    {
        var cfg = ConfigStore.Parse("{\"PendingRestart\": true, \"Tabs\": [{\"Name\": \"Atlas\", \"Llm\": \"claude\", \"Model\": \"claude-opus-5-5\", \"PendingRestart\": true, \"Enabled\": true}]}")!;
        var vm = new MainViewModel(cfg) { StopTabForeground = (pid, _) => { lock (_stopped) _stopped.Add(pid); } };
        var row = vm.Tabs[0];
        Assert.False(row.PendingRestart);
        row.SetState(TabState.Running, null, activity: Activity.Idle);
        vm.RestartWhenIdle(row, TabState.Running, Activity.Idle);
        Assert.Empty(_stopped);
        Assert.False(row.Restarting);
        Assert.DoesNotContain("PendingRestart", System.Text.Json.JsonSerializer.Serialize(cfg, ConfigJsonContext.Default.AppConfig));
    }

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

    // #364: a restart is not judged while the tab updates its CLI, and a retry never opens a second tab while the row's shell lives.

    private static TabLog Log(string events) => TabLog.Parse("1000 start pid=1 starttime=2\n" + events);

    private static void WriteLog(TabSession session, TabViewModel row, string events) =>
        File.WriteAllText(Path.Combine(session.Directory, row.TrackId! + ".log"), "1000 start pid=1 starttime=2\n" + events);

    /// <summary>The row's shell (pid 1, start time 2) lives, or is gone.</summary>
    private static void Shell(MainViewModel vm, bool alive) => vm.TabLiveness = _ => pid => alive && pid == 1 ? 2 : null;

    [Fact]
    public void TheLogTracksTheUpdateAndAQueuedRestartUntilTheCliStarts()
    {
        var log = Log("2000 cli-start\n3000 cli-exit rc=143\n3001 next-start\n3500 update-start cli=claude\n");
        Assert.Equal((3500L, 3001L), (log.UpdatingSince, log.NextAt));
        Assert.Null(Log("3500 update-start cli=claude\n3600 update-end\n").UpdatingSince);
        // An update killed outright logs no end: the CLI's start or exit, or the shell's exit, ends it.
        foreach (var end in new[] { "4000 cli-start\n", "4000 cli-exit rc=0\n", "4000 exit\n" })
        {
            var after = Log("3001 next-start\n3500 update-start cli=claude\n" + end);
            Assert.Null(after.UpdatingSince);
            Assert.Null(after.NextAt);
        }
        // tab-lib.sh's bs_update waits and updates for as long as the limits the verdict allows for.
        Assert.Contains($"flock -w {TabStatus.UpdateLockSeconds} 8", TabSession.Lib);
        Assert.Contains($"bs_up_limit={TabStatus.UpdateLimitSeconds}\n", TabSession.Lib.Replace("\r\n", "\n"));
        Assert.True(TabViewModel.RestartUpdateLimit > TimeSpan.FromSeconds(TabStatus.UpdateLockSeconds + TabStatus.UpdateLimitSeconds));
    }

    [Fact]
    public void TheCliUpdateBeforeTheNewCliExtendsTheWait()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        var seen = DateTime.UtcNow.AddSeconds(10);
        var updating = Log("2000 cli-start\n3000 cli-exit rc=143\n3001 next-start\n3500 update-start cli=claude\n");
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, updating, seen));
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, updating, seen + TabViewModel.RestartUpdateLimit - TimeSpan.FromSeconds(1)));
        Assert.True(row.Restarting);
        Assert.False(vm.Error.IsVisible);
        // The update is over: the new CLI's start gets the in-place limit from the poll that saw it end.
        var updated = Log("2000 cli-start\n3000 cli-exit rc=143\n3001 next-start\n3500 update-start cli=claude\n90000 update-end\n");
        var ended = seen.AddSeconds(300);
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, updated, ended));
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, updated, ended + TabViewModel.RestartInPlaceLimit - TimeSpan.FromSeconds(1)));
        Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, TabState.Running, Log("2000 cli-start\n3000 cli-exit rc=143\n91000 cli-start\n"), ended.AddSeconds(31)));
        Assert.False(vm.Error.IsVisible);
    }

    [Fact]
    public void AnUpdateThatOutlastsItsOwnLimitsEndsTheRestart()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        var seen = DateTime.UtcNow;
        var updating = Log("2000 cli-start\n3000 cli-exit rc=143\n3500 update-start cli=claude\n");
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.CliExited, updating, seen));
        Assert.Equal(RestartProgress.TimedOut, vm.AdvanceRestart(row, TabState.CliExited, updating, seen + TabViewModel.RestartUpdateLimit));
        Assert.Equal(Loc.Format("err.restartUndelivered", "Atlas"), vm.Error.Text);
        // A closed tab ends it at once, update or not.
        vm.Restart(row);
        row.BeginRestart(TabViewModel.RestartInPlaceLimit, 2000, seen);
        Assert.Equal(RestartProgress.Failed, vm.AdvanceRestart(row, TabState.Lost, updating, seen.AddSeconds(1)));
    }

    [Fact]
    public void AnEarlierExitIsNoFailureOnceTheShellRunsTheQueuedRestart()
    {
        var (vm, row, _) = Changed();
        vm.RestartChanged(row);
        // A tab whose CLI never started (no cli-start) reads as not started after the exit, until next-start says the restart runs.
        Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.NotStarted, Log("3000 cli-exit rc=143\n3001 next-start\n"), DateTime.UtcNow));
        Assert.Equal(RestartProgress.Failed, vm.AdvanceRestart(row, TabState.NotStarted, Log("3000 cli-exit rc=143\n"), DateTime.UtcNow));
    }

    [Fact]
    public void ARestartBeforeTheCliStartedWaitsForTheCli()
    {
        var (vm, row, session) = Changed();
        var before = Log("1500 update-start cli=claude\n");
        row.RefreshInputState(before, null);
        vm.RestartChanged(row);
        // Nothing is queued or stopped while the shell updates the CLI: the restart waits like one for idle.
        Assert.False(row.Restarting);
        Assert.True(row.PendingRestart);
        Assert.Null(Next(session, row));
        vm.RestartWhenIdle(row, TabState.Running, Activity.Idle, before);
        Assert.Null(Next(session, row));
        lock (_stopped) Assert.Empty(_stopped);
        // Its CLI started and is idle: now it restarts in place.
        vm.RestartWhenIdle(row, TabState.Running, Activity.Idle, Log("1500 update-start cli=claude\n1600 update-end\n2000 cli-start\n2100 ready\n"));
        Assert.NotNull(Next(session, row));
        Assert.True(row.Restarting);
        Assert.True(SpinWait.SpinUntil(() => { lock (_stopped) return _stopped.Count > 0; }, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void RetryWhileTheShellStillRunsTheRestartWaitsInsteadOfOpeningASecondTab()
    {
        var (vm, row, session) = Changed();
        Shell(vm, alive: true);
        vm.RestartChanged(row);
        var track = row.Track;
        // The incident's shape, from a tab-lib.sh before #364: the stop ended the CLI and the shell took the queued restart
        // (its .next is gone), whose CLI update logs nothing.
        File.Delete(Path.Combine(session.Directory, track!.Id + ".next"));
        WriteLog(session, row, "2000 cli-start\n3000 cli-exit rc=143\n");
        Assert.Equal(RestartProgress.TimedOut, vm.AdvanceRestart(row, TabState.CliExited, Log("2000 cli-start\n3000 cli-exit rc=143\n"),
            DateTime.UtcNow + TabViewModel.RestartInPlaceLimit + TimeSpan.FromSeconds(1)));
        row.SetState(TabState.CliExited, 143);
        Assert.Equal(ErrorKind.Restart, vm.Error.Kind);
        vm.Error.Retry();
        Assert.Same(track, row.Track);
        Assert.True(row.Restarting);
        Assert.False(vm.Error.IsVisible);
        Assert.Equal(Loc.Format("status.restartWaiting", "Atlas"), vm.Status);
        Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, TabState.Running, Log("2000 cli-start\n3000 cli-exit rc=143\n9000 cli-start\n"), DateTime.UtcNow));
    }

    [Fact]
    public void RetryWaitsForARestartTheShellReportsRunningEvenWithoutBoosterAIsOwnRecord()
    {
        var (vm, row, session) = Changed();
        Shell(vm, alive: true);
        row.SetState(TabState.CliExited, 143);
        // A current tab-lib.sh says it took the restart (next-start) and updates the CLI; BoosterAI did not queue it this run.
        WriteLog(session, row, "2000 cli-start\n3000 cli-exit rc=143\n3001 next-start\n3500 update-start cli=claude\n");
        var track = row.Track;
        vm.Restart(row);
        Assert.Same(track, row.Track);
        Assert.True(row.Restarting);
    }

    [Fact]
    public void RetryOnARowWhoseShellIsGoneOpensItAgain()
    {
        var (vm, row, session) = Changed();
        Shell(vm, alive: false);
        row.SetState(TabState.Lost, null);
        WriteLog(session, row, "2000 cli-start\n");
        var track = row.Track;
        vm.Restart(row);
        Assert.NotSame(track, row.Track);
        Assert.NotSame(session, row.Session);
    }

    [Fact]
    public void RetryOnARowWhoseCliRunsAgainChangesNothing()
    {
        var (vm, row, session) = Changed();
        Shell(vm, alive: true);
        vm.RestartChanged(row);
        File.Delete(Path.Combine(session.Directory, row.TrackId + ".next"));
        WriteLog(session, row, "2000 cli-start\n3000 cli-exit rc=143\n9000 cli-start\n");
        row.EndRestart();
        var track = row.Track;
        vm.Restart(row);
        Assert.Same(track, row.Track);
        Assert.False(row.Restarting);
        Assert.Equal(Loc.Format("status.restartRunning", "Atlas"), vm.Status);
    }

    [Fact]
    public void ALiveShellThatTakesNoRestartIsReportedNotOpenedTwice()
    {
        var (vm, row, session) = Changed();
        Shell(vm, alive: true);
        row.SetState(TabState.CliExited, 1);
        // The CLI ended and nothing is queued or running, but the shell never said it can take a restart (no restart-ready).
        WriteLog(session, row, "2000 cli-start\n3000 cli-exit rc=1\n");
        var track = row.Track;
        vm.Restart(row);
        Assert.Same(track, row.Track);
        Assert.False(row.Restarting);
        Assert.Equal(ErrorKind.RestartUnavailable, vm.Error.Kind);
        Assert.Equal(Loc.Format("err.restartBusy", "Atlas"), vm.Error.Text);
    }
}
