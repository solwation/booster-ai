using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class MaintenanceRestartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-maintenance-" + Guid.NewGuid().ToString("N"));
    private readonly MainViewModel _vm;
    private readonly AppConfig _config;
    private readonly TabSession _session;
    private readonly List<MaintenanceTab> _open = [];
    private readonly WslMaintenanceRestart _restart = new();
    private readonly List<string> _calls = [];
    public MaintenanceRestartTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        _config = new AppConfig { Notifications = false, Tabs = [new() { Name = "Atlas", Directory = "~/atlas", SubTabs = [new() { Name = "Review", Directory = "~/atlas" }] }] };
        _vm = new(_config);
        _session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var row in _vm.Tabs)
        {
            var cfg = row.ToConfig(forLaunch: true);
            row.LaunchedAs = cfg; row.Session = _session; row.Track = _session.NewTrack();
            row.SetState(TabState.Running, null, activity: Activity.Idle);
            _open.Add(new(row, cfg, _session, row.Track!, 1000));
        }
        _restart.Current = () => _open.ToList();
        _restart.StillOpen = _open.Contains;
        _restart.Idle = _ => true;
        _restart.Capture = t => { _calls.Add("save:" + t.Config.Id); return Task.FromResult(t); };
        _restart.Persist = () => _calls.Add("persist");
        _restart.Stop = () => { _calls.Add("stop"); return Task.FromResult(""); };
        _restart.Probe = _ => { _calls.Add("probe"); return Task.FromResult(""); };
        _restart.Reopen = t => { _calls.Add("open:" + t.Config.Id); return Task.FromResult(""); };
        _restart.Offer("Ubuntu");
    }
    public void Dispose() { _restart.Dispose(); _vm.Dispose(); TestFolder.Delete(_root); }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WatchdogNeedsConsentAndTwoTimeoutsAndResumesOnlyConfirmedIds(bool enabled, bool twice)
    {
        _config.AutoRecoverWsl = enabled;
        var ids = _open.Select(_ => Guid.NewGuid().ToString()).ToList();
        foreach (var t in _open)
        {
            t.Row.ShellPid = 42;
            t.Row.RefreshInputState(new TabLog(42, 1, true, null, false) { CliStartAt = 1000 }, null);
        }
        _vm.MaintenanceCommand = (_, _) => new(true, false, 0,
            string.Concat(ids.Select((id, i) => $"TAB={i}\nBOOSTER_CONVERSATION={id}\n")), TimeSpan.Zero);
        _vm.ProbeWsl = d => WslProbeOutcome.Answered(d, TimeSpan.Zero);
        await _vm.CheckRunningWslAsync(periodic: true);
        await _vm.IdentityCheck;
        var probes = 0;
        var stops = 0;
        var resumed = new List<string?>();
        _vm.MaintenanceRestart.Stop = () => { stops++; return Task.FromResult(""); };
        _vm.MaintenanceRestart.Probe = _ => Task.FromResult("");
        _vm.MaintenanceRestart.Reopen = t => { resumed.Add(t.Config.ResumeSession); return Task.FromResult("failed"); };
        _vm.ProbeWsl = d => ++probes == 1 || twice ? new(WslProbeKind.Timeout, d, WslHealth.ProbeLimit)
            : WslProbeOutcome.Answered(d, TimeSpan.Zero);
        await _vm.CheckRunningWslAsync(periodic: true);
        Assert.Equal(enabled ? 2 : 1, probes);
        Assert.Equal(!enabled, _vm.WslDown.IsVisible);
        Assert.Equal(twice ? 1 : 0, stops);
        if (!twice) return;
        Assert.Equal(ids, resumed);
        Assert.True(_vm.MaintenanceRestart.CanRetry);
        Assert.Contains("failed", _vm.MaintenanceRestart.Details);
        _vm.MaintenanceRestart.Dismiss();
        await _vm.CheckRunningWslAsync(periodic: true);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task WatchdogDoesNotStopWslAfterTheLastRunningTabCloses()
    {
        _config.AutoRecoverWsl = true;
        var reply = new TaskCompletionSource<WslProbeOutcome>();
        _vm.ProbeWsl = _ => throw new InvalidOperationException();
        _vm.RunWslWork = _ => reply.Task;
        _vm.MaintenanceRestart.Stop = () => throw new Exception("unexpected shutdown");
        var check = _vm.CheckRunningWslAsync(periodic: true);
        foreach (var t in _open) t.Row.SetState(TabState.Closed, null);
        reply.SetResult(new(WslProbeKind.Timeout, "Ubuntu", WslHealth.ProbeLimit));
        await check;
        Assert.False(_vm.WslDown.IsVisible);
        Assert.False(_vm.MaintenanceRestart.IsVisible);
    }

    [Fact]
    public async Task EmergencyDoesNotGuessAConversationOrRunCaptureOnFrozenLinux()
    {
        await _restart.RestartAsync(true, recovery: _open);
        Assert.Equal(new[] { "persist", "stop", "probe" }, _calls);
        Assert.Contains(Loc.Get("maintenanceRestart.missingId"), _restart.Details);
    }

    [Fact]
    public async Task ConfirmationAndSavingPrecedeStopAndReopenKeepsSameRows()
    {
        await _restart.RestartAsync(false);
        Assert.Empty(_calls);
        var rows = _open.Select(t => t.Row).ToList();
        await _restart.RestartAsync(true);
        Assert.Equal(_open.Count + 2, _calls.IndexOf("probe"));
        Assert.True(_calls.IndexOf("persist") < _calls.IndexOf("stop"));
        Assert.Equal(rows, _open.Select(t => t.Row));
        Assert.Equal(_open.Count, _calls.Count(c => c.StartsWith("open:")));
        Assert.False(_restart.CanRetry);
        Assert.False(_restart.IsBusy);
    }

    [Theory]
    [InlineData(Activity.Unknown)]
    [InlineData(Activity.Working)]
    [InlineData(Activity.Busy)]
    public async Task NonIdleNeverReleasesQueueAndWaitCanBeCancelled(Activity activity)
    {
        _restart.Idle = _ => activity == Activity.Idle;
        _restart.Wait(true);
        await _restart.TickAsync();
        Assert.True(_restart.IsWaiting);
        Assert.Empty(_calls);
        _restart.CancelWait();
        _restart.Idle = _ => true;
        await _restart.TickAsync();
        Assert.Empty(_calls);
        Assert.False(_restart.IsWaiting);
    }

    [Fact]
    public async Task ActivityDuringCaptureFailsFinalIdleRecheckAndClosedRowIsNotResurrected()
    {
        var idle = false;
        _restart.Idle = _ => idle;
        _restart.Wait(true);
        _open.RemoveAt(1);
        idle = true;
        _restart.Capture = t => { idle = false; return Task.FromResult(t); };
        await _restart.TickAsync();
        Assert.DoesNotContain("stop", _calls);
        Assert.True(_restart.IsWaiting);
        _restart.Capture = Task.FromResult;
        idle = true;
        await _restart.TickAsync();
        Assert.Single(_calls, c => c.StartsWith("open:"));
    }

    [Fact]
    public async Task QuestionOrUnknownShellBlocksEvenWhenEveryTrackedAgentIsIdle()
    {
        _restart.ExternalIdle = () => false;
        _restart.Wait(true);
        await _restart.TickAsync();
        Assert.Empty(_calls);
        Assert.True(_restart.IsWaiting);
    }

    [Fact]
    public async Task FailedCaptureNeverStopsAndReportsRetry()
    {
        _restart.Capture = _ => throw new IOException("state missing");
        await _restart.RestartAsync(true);
        Assert.DoesNotContain("stop", _calls);
        Assert.True(_restart.CanRetry);
        Assert.Contains("state missing", _restart.Details);
    }

    [Fact]
    public async Task PartialRecoveryRetriesOnlyFailedRowsWithoutAnotherShutdown()
    {
        var fail = _open[1];
        _restart.Reopen = t => { _calls.Add("open:" + t.Config.Id); return Task.FromResult(t == fail ? "timeout" : ""); };
        await _restart.RestartAsync(true);
        Assert.True(_restart.CanRetry);
        _restart.Reopen = t => { _calls.Add("retry:" + t.Config.Id); return Task.FromResult(""); };
        await _restart.RetryAsync();
        Assert.Single(_calls, c => c == "stop");
        Assert.Equal(new[] { "retry:" + fail.Config.Id }, _calls.Where(c => c.StartsWith("retry:")));
        Assert.False(_restart.CanRetry);
    }

    [Fact]
    public async Task OneThrowingRowDoesNotPreventOthersAndOnlyItsFailureIsRetried()
    {
        var fail = _open[0];
        _restart.Reopen = t =>
        {
            _calls.Add("open:" + t.Config.Id);
            if (t == fail) throw new IOException("synthetic failure");
            return Task.FromResult("");
        };
        await _restart.RestartAsync(true);
        Assert.Equal(2, _calls.Count(c => c.StartsWith("open:")));
        Assert.True(_restart.CanRetry);
        _restart.Reopen = t => { _calls.Add("retry:" + t.Config.Id); return Task.FromResult(""); };
        await _restart.RetryAsync();
        Assert.Equal(new[] { "retry:" + fail.Config.Id }, _calls.Where(c => c.StartsWith("retry:")));
    }

    [Fact]
    public async Task ShellFailureIsPartialAndRetryDoesNotRepeatSuccessfulAgentRows()
    {
        var shellAttempts = 0;
        _restart.RestoreShells = () => ++shellAttempts == 1 ? "WSL shell failed" : "";
        await _restart.RestartAsync(true);
        Assert.True(_restart.CanRetry);
        Assert.Contains("WSL shell failed", _restart.Details);
        await _restart.RetryAsync();
        Assert.Equal(2, shellAttempts);
        Assert.Equal(2, _calls.Count(c => c.StartsWith("open:")));
        Assert.False(_restart.CanRetry);
    }

    [Fact]
    public async Task FinalCpuCheckRejectsUnknownProcessesAndNewBackgroundWork()
    {
        var t = _open[0];
        t.Row.ShellPid = 100;
        File.WriteAllText(Path.Combine(_session.Directory, t.Track.Id + ".log"), "100 start pid=100 starttime=2\n1000 cli-start\n1100 idle\n");
        _vm.MaintenanceDelay = _ => Task.CompletedTask;
        _vm.MaintenanceProcesses = _ => null;
        Assert.False(await _vm.MaintenanceRestart.FinalIdle([t]));
        foreach (var active in new[] { false, true })
        {
            var snapshots = new Queue<ProcSnapshot>(new[]
            {
                new ProcSnapshot(new Dictionary<int, ProcEntry> { [100] = new(1, "bash", 0, 2) }, 1000),
                new ProcSnapshot(new Dictionary<int, ProcEntry> { [100] = new(1, "bash", active ? 25 : 0, 2) }, 1025)
            });
            _vm.MaintenanceProcesses = _ => snapshots.Dequeue();
            Assert.Equal(!active, await _vm.MaintenanceRestart.FinalIdle([t]));
        }
    }

    [Fact]
    public async Task OneShotIsNeverIncludedInRecoveryOrRetryWhenAnotherTabFails()
    {
        var once = _open[0];
        once.Config.NonInteractive = true;
        once.Config.Command = "/deploy-once";
        var stopped = new List<MaintenanceTab>();
        _restart.LeaveStopped = stopped.Add;
        _restart.Reopen = t => { _calls.Add("open:" + t.Config.Id); return Task.FromResult("failed"); };
        await _restart.RestartAsync(true);
        Assert.Equal(new[] { once }, stopped);
        Assert.Equal(new[] { "open:" + _open[1].Config.Id }, _calls.Where(c => c.StartsWith("open:")));
        _restart.Reopen = t => { _calls.Add("retry:" + t.Config.Id); return Task.FromResult(""); };
        await _restart.RetryAsync();
        Assert.Equal(new[] { "retry:" + _open[1].Config.Id }, _calls.Where(c => c.StartsWith("retry:")));
        Assert.Single(stopped);
        Assert.Equal("/deploy-once", once.Config.Command);
        Assert.True(once.Config.NonInteractive);
        Assert.Contains(Loc.Get("maintenanceRestart.oneShot"), _restart.Details);
    }

    [Fact]
    public async Task RealAdapterLeavesOneShotTabsStoppedAndKeepsPermanentConfiguration()
    {
        var ids = _open.Select(t => t.Row.Id).ToHashSet();
        foreach (var t in _open)
        {
            t.Row.Command = "/deploy-once";
            t.Row.NonInteractive = true;
            t.Row.LaunchedAs = t.Row.ToConfig(forLaunch: true);
        }
        var stops = 0;
        _vm.ShutdownWsl = () => { stops++; return ""; };
        _vm.ProbeWsl = d => WslProbeOutcome.Answered(d, TimeSpan.Zero);
        _vm.RunWslWork = work => Task.FromResult(work());
        _vm.MaintenanceRestart.Offer("Ubuntu");
        await _vm.MaintenanceRestart.RestartAsync(true);
        await _vm.MaintenanceRestart.RetryAsync();
        Assert.Equal(1, stops);
        Assert.False(_vm.MaintenanceRestart.CanRetry);
        Assert.All(_open, t =>
        {
            Assert.False(t.Row.HasOpenTerminal);
            Assert.Null(t.Row.Track);
            Assert.Equal(t.Config.Id, t.Row.Id);
            Assert.Equal("/deploy-once", t.Row.Command);
            Assert.True(t.Row.NonInteractive);
        });
        Assert.DoesNotContain(TestTerminal.Requests, r => r.Tabs.Any(t => ids.Contains(t.Id)));
        Assert.Contains(Loc.Get("maintenanceRestart.oneShot"), _vm.MaintenanceRestart.Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissEndsFailedLedgerWithoutProcessesAndAllowsANewOffer(bool partial)
    {
        _open[0].Config.NonInteractive = true;
        _open[0].Config.Command = "/deploy-once";
        _session.SaveTab(_open[0].Track.Id, _open[0].Config);
        var metadata = Path.Combine(_session.Directory, _open[0].Track.Id + ".tab.json");
        var before = File.ReadAllText(metadata);
        if (partial) _restart.Reopen = _ => Task.FromResult("failed");
        else _restart.Capture = _ => throw new IOException("failed capture");
        await _restart.RestartAsync(true);
        Assert.True(_restart.CanRetry);
        var calls = _calls.Count;
        _restart.Dismiss();
        Assert.False(_restart.CanRetry);
        Assert.Equal(calls, _calls.Count);
        Assert.Equal(before, File.ReadAllText(metadata));
        _restart.Offer("Ubuntu");
        Assert.True(_restart.IsVisible);
        Assert.True(_restart.CanAct);
        Assert.Equal(calls, _calls.Count);
        _restart.Capture = Task.FromResult;
        _restart.Reopen = t => { _calls.Add("new:" + t.Config.Id); return Task.FromResult(""); };
        await _restart.RestartAsync(true);
        Assert.Equal(new[] { "new:" + _open[1].Config.Id }, _calls.Where(c => c.StartsWith("new:")));
        Assert.False(_restart.CanRetry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedTargetDuringCaptureOrPersistPreventsShutdown(bool duringPersist)
    {
        var stops = 0;
        var current = _vm.MaintenanceRestart.Current;
        _vm.MaintenanceRestart.Current = () => current().Take(1).ToList();
        _vm.ShutdownWsl = () => { stops++; return ""; };
        if (duringPersist)
        {
            _vm.MaintenanceRestart.Capture = Task.FromResult;
            _vm.MaintenanceRestart.Persist = () => _config.WslDistro = "Debian";
            _vm.MaintenanceRestart.Offer("Ubuntu");
            await _vm.MaintenanceRestart.RestartAsync(true);
        }
        else
        {
            PrepareOneNativeRow();
            _vm.ShutdownWsl = () => { stops++; return ""; };
            _vm.MaintenanceCommand = (args, _) =>
            {
                Assert.Equal("Ubuntu", args[1]);
                _config.WslDistro = "Debian";
                return new(true, false, 0, "BOOSTER_CONVERSATION=11111111-1111-1111-1111-111111111111", TimeSpan.Zero);
            };
            await _vm.MaintenanceRestart.RestartAsync(true);
        }
        Assert.Equal(0, stops);
        Assert.True(_vm.MaintenanceRestart.CanRetry);
        Assert.Contains("Ubuntu", _vm.MaintenanceRestart.Details);
        await _vm.MaintenanceRestart.RetryAsync();
        Assert.Equal(0, stops);
    }

    private void PrepareOneNativeRow()
    {
        var row = _open[0].Row;
        row.ShellPid = 100;
        row.RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n1100 idle\n"), null);
        File.WriteAllText(Path.Combine(_session.Directory, row.Track!.Id + ".log"), "100 start pid=100 starttime=2\n1000 cli-start\n1100 idle\n");
        var current = _vm.MaintenanceRestart.Current;
        _vm.MaintenanceRestart.Current = () => current().Take(1).ToList();
        _vm.ShutdownWsl = () => "";
        _vm.RunWslWork = work => Task.FromResult(work());
        _vm.ProbeWsl = d => WslProbeOutcome.Answered(d, TimeSpan.Zero);
        _vm.MaintenanceRestart.Offer("Ubuntu");
    }

    [Fact]
    public async Task RetryUsesCapturedDistroEvenAfterDirectSettingsChange()
    {
        PrepareOneNativeRow();
        var targets = new List<string>();
        _vm.MaintenanceCommand = (args, _) =>
        { targets.Add(args[1]); return new(true, false, 0, "BOOSTER_CONVERSATION=11111111-1111-1111-1111-111111111111", TimeSpan.Zero); };
        _vm.ProbeWsl = d => { targets.Add(d); return new(WslProbeKind.Error, d, TimeSpan.Zero); };
        await _vm.MaintenanceRestart.RestartAsync(true);
        Assert.True(_vm.MaintenanceRestart.CanRetry);
        _config.WslDistro = "Debian";
        _vm.ProbeWsl = d => { targets.Add(d); return WslProbeOutcome.Answered(d, TimeSpan.Zero); };
        _vm.MaintenanceDelay = _ =>
        {
            var row = _open[0].Row;
            File.WriteAllText(Path.Combine(row.Session!.Directory, row.Track!.Id + ".log"), "2000 cli-start\n");
            return Task.CompletedTask;
        };
        await _vm.MaintenanceRestart.RetryAsync();
        Assert.False(_vm.MaintenanceRestart.CanRetry);
        Assert.All(targets, d => Assert.Equal("Ubuntu", d));
        var request = Assert.Single(TestTerminal.Requests, r => r.Tabs.Any(t => t.Id == _open[0].Row.Id));
        Assert.Equal("Ubuntu", request.Config.WslDistro);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactIdStaysDurableUntilVerifiedIncludingRetry(bool fails)
    {
        PrepareOneNativeRow();
        const string id = "11111111-1111-1111-1111-111111111111";
        _vm.MaintenanceCommand = (_, _) => new(true, false, 0, "BOOSTER_CONVERSATION=" + id, TimeSpan.Zero);
        var row = _open[0].Row;
        TabConfig Metadata() => System.Text.Json.JsonSerializer.Deserialize<TabConfig>(File.ReadAllText(Path.Combine(row.Session!.Directory, row.Track!.Id + ".tab.json")))!;
        _vm.MaintenanceDelay = _ =>
        {
            Assert.Equal(id, Metadata().ResumeSession);
            if (fails) File.WriteAllText(Path.Combine(row.Session!.Directory, row.Track!.Id + ".log"), "2000 cli-start\n2100 cli-exit rc=1\n");
            return Task.CompletedTask;
        };
        await _vm.MaintenanceRestart.RestartAsync(true);
        Assert.True(_vm.MaintenanceRestart.CanRetry);
        Assert.Equal(id, Metadata().ResumeSession);
        Assert.Null(row.LaunchedAs!.ResumeSession);
        _vm.MaintenanceDelay = _ =>
        {
            Assert.Equal(id, Metadata().ResumeSession);
            File.WriteAllText(Path.Combine(row.Session!.Directory, row.Track!.Id + ".log"), "3000 cli-start\n");
            return Task.CompletedTask;
        };
        await _vm.MaintenanceRestart.RetryAsync();
        Assert.False(_vm.MaintenanceRestart.CanRetry);
        Assert.Null(Metadata().ResumeSession);
        Assert.Equal(fails ? 2 : 1, TestTerminal.Requests.Count(r => r.Tabs.Any(t => t.Id == row.Id)));
    }

    [Fact]
    public async Task ProbeFailureRetriesRecoveryAndNeverStopsTwice()
    {
        _restart.Probe = _ => Task.FromResult("WSL timed out");
        await _restart.RestartAsync(true);
        Assert.True(_restart.CanRetry);
        Assert.DoesNotContain(_calls, c => c.StartsWith("open:"));
        _restart.Probe = _ => Task.FromResult("");
        await _restart.RetryAsync();
        Assert.Single(_calls, c => c == "stop");
    }

    [Fact]
    public async Task CancelDuringStateCapturePreventsShutdown()
    {
        var idle = false;
        _restart.Idle = _ => idle;
        _restart.Wait(true);
        var gate = new TaskCompletionSource<MaintenanceTab>();
        _restart.Capture = _ => gate.Task;
        idle = true;
        var attempt = _restart.TickAsync();
        Assert.True(_restart.IsBusy);
        _restart.CancelWait();
        gate.SetResult(_open[0]);
        await attempt;
        Assert.DoesNotContain("stop", _calls);
        Assert.False(_restart.IsWaiting);
    }

    [Fact]
    public async Task DisposalDuringCapturePreventsShutdown()
    {
        var gate = new TaskCompletionSource<MaintenanceTab>();
        _restart.Capture = _ => gate.Task;
        var task = _restart.RestartAsync(true);
        _restart.Dispose();
        gate.SetResult(_open[0]);
        await task;
        Assert.DoesNotContain("stop", _calls);
    }

    [Fact]
    public async Task MutualExclusionPreventsStopAndDoubleInvocation()
    {
        _restart.MayStart = () => false;
        await _restart.RestartAsync(true);
        Assert.Empty(_calls);
        _restart.MayStart = () => true;
        var gate = new TaskCompletionSource<string>();
        _restart.Stop = () => { _calls.Add("stop"); return gate.Task; };
        var first = _restart.RestartAsync(true);
        await _restart.RestartAsync(true);
        Assert.Single(_calls, c => c == "stop");
        Assert.True(_restart.IsBusy);
        gate.SetResult("");
        await first;
    }

    [Fact]
    public void SameDirectorySubtabsKeepDifferentExactConversationsThroughMetadataAndWslMapping()
    {
        var ids = new[] { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222" };
        Assert.Equal(2, _open.Count);
        for (var i = 0; i < 2; i++)
        {
            var cfg = _open[i].Config;
            cfg.Llm = "codex"; cfg.ResumeSession = ids[i];
            cfg.AccountDirectory = "~/account-one";
            _session.SaveTab(_open[i].Track.Id, cfg);
            var copy = ConfigStore.Copy(new AppConfig { Tabs = [cfg] }).Tabs[0];
            Assert.Equal(ids[i], copy.ResumeSession);
            var script = Launcher.TabScript(Launcher.InWsl(copy), track: _open[i].Track, resume: true);
            Assert.Contains(ids[i], script);
            Assert.DoesNotContain(ids[1 - i], script);
            Assert.DoesNotContain("resume --last", script);
            Assert.DoesNotContain("bs_rc=", script); // no silent fresh fallback for a captured conversation
        }
    }


    [Fact]
    public async Task RealAdapterCapturesSameDirectoryIdsReopensOnceAndDoesNotPinFutureConversations()
    {
        var ids = new[] { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222" };
        for (var i = 0; i < _open.Count; i++)
        {
            var row = _open[i].Row;
            row.ShellPid = 100 + i;
            row.RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n1100 idle\n"), null);
            File.WriteAllText(Path.Combine(_session.Directory, row.Track!.Id + ".log"), "100 start pid=100 starttime=2\n1000 cli-start\n1100 idle\n");
        }
        var stops = 0;
        _vm.ShutdownWsl = () => { stops++; return ""; };
        _vm.MaintenanceCommand = (args, _) =>
        {
            var row = _open.Single(t => args.Last().Contains(t.Track.Id + ".transcript")).Row;
            var index = _open.FindIndex(t => t.Row == row);
            return new(true, false, 0, "BOOSTER_CONVERSATION=" + ids[index], TimeSpan.Zero);
        };
        _vm.ProbeWsl = d => WslProbeOutcome.Answered(d, TimeSpan.Zero);
        _vm.RunWslWork = work => Task.FromResult(work());
        _vm.MaintenanceDelay = _ =>
        {
            foreach (var t in _open)
                File.WriteAllText(Path.Combine(t.Row.Session!.Directory, t.Row.Track!.Id + ".log"), "100 start pid=123 starttime=2\n2000 cli-start\n");
            return Task.CompletedTask;
        };
        _vm.MaintenanceRestart.Offer("Ubuntu");
        await _vm.MaintenanceRestart.RestartAsync(true);
        Assert.Equal(1, stops);
        Assert.False(_vm.MaintenanceRestart.CanRetry);
        Assert.All(_open, t => Assert.NotSame(t.Track, t.Row.Track));
        Assert.All(_open, t => Assert.Null(t.Row.LaunchedAs!.ResumeSession));
        Assert.All(_open, t => Assert.Equal(t.Config.Id, t.Row.Id));
        Assert.Equal(2, TestTerminal.Requests.Count(r => r.Config.Tabs.Any(t => ids.Contains(t.ResumeSession) && _open.Any(own => own.Row.Id == t.Id))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishedOpenCliIsIdleInRealAdapterUnlessAQuestionRemains(bool oneShot)
    {
        var t = _open[0];
        if (oneShot) { t.Row.Command = "/deploy-once"; t.Row.NonInteractive = true; t.Row.LaunchedAs = t.Row.ToConfig(forLaunch: true); }
        var text = "100 start pid=100 starttime=2\n1000 cli-start\n1100 cli-exit rc=0\n";
        t.Row.RefreshInputState(TabLog.Parse(text), null);
        t.Row.SetState(TabState.CliExited, 0, activity: Activity.Unknown);
        File.WriteAllText(Path.Combine(_session.Directory, t.Track.Id + ".log"), text);
        var current = _vm.MaintenanceRestart.Current().First();
        Assert.True(_vm.MaintenanceRestart.Idle(current));
        File.WriteAllText(Path.Combine(_session.Directory, TabChannel.EventsFile(t.Track.Id)),
            "{\"v\":1,\"kind\":\"question\",\"id\":\"q1\",\"text\":\"Choose\",\"at\":2000,\"options\":[\"Yes\",\"No\"]}\n");
        Assert.False(_vm.MaintenanceRestart.Idle(current));
    }

    [Fact]
    public void RealIdleAdapterRejectsFreshActivityAndQuestionsEvenWithStaleIdleRow()
    {
        var t = _open[0];
        t.Row.RefreshInputState(TabLog.Parse("1000 cli-start\n1100 idle\n"), null);
        var current = _vm.MaintenanceRestart.Current().First();
        var log = Path.Combine(_session.Directory, t.Track.Id + ".log");
        File.WriteAllText(log, "1000 cli-start\n1100 idle\n");
        Assert.True(_vm.MaintenanceRestart.Idle(current));
        File.AppendAllText(log, "1200 busy\n");
        Assert.False(_vm.MaintenanceRestart.Idle(current));
        File.WriteAllText(log, "1000 cli-start\n1100 idle\n");
        File.WriteAllText(Path.Combine(_session.Directory, TabChannel.EventsFile(t.Track.Id)),
            "{\"v\":1,\"kind\":\"question\",\"id\":\"q1\",\"text\":\"Choose\",\"at\":2000,\"options\":[\"Yes\",\"No\"]}\n");
        Assert.False(_vm.MaintenanceRestart.Idle(current));
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task CodexReaderSelectsOnlyTheTracksProcessDescendants()
    {
        var proc = Path.Combine(_root, "proc");
        var ids = new[] { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222" };
        for (var i = 0; i < 2; i++)
        {
            var parent = (100 + i * 10).ToString();
            var child = (101 + i * 10).ToString();
            foreach (var (pid, ppid) in new[] { (parent, "1"), (child, parent) })
            {
                Directory.CreateDirectory(Path.Combine(proc, pid, "fd"));
                File.WriteAllText(Path.Combine(proc, pid, "stat"), pid + " (codex) S " + ppid + " 0 0");
                File.WriteAllText(Path.Combine(proc, pid, "environ"), "");
            }
            var rollout = Path.Combine(_root, "rollout-" + i + ".jsonl");
            File.WriteAllText(rollout, "{\"payload\":{\"id\":\"" + ids[i] + "\",\"cwd\":\"/same/project\"}}\n");
            File.CreateSymbolicLink(Path.Combine(proc, child, "fd", "3"), rollout);
        }
        for (var i = 0; i < 2; i++)
        {
            using var process = new System.Diagnostics.Process { StartInfo = new("python3")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
            foreach (var arg in new[] { "-c", MaintenanceConversation.Reader, "codex", (100 + i * 10).ToString(), "unused", proc }) process.StartInfo.ArgumentList.Add(arg);
            try
            {
                process.Start();
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, process.ExitCode);
                Assert.Empty(await error);
                Assert.Equal(ids[i], MaintenanceConversation.ReadId(await output));
            }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
        }
    }

    [Theory]
    [InlineData("BOOSTER_CONVERSATION=11111111-1111-1111-1111-111111111111", true)]
    [InlineData("BOOSTER_CONVERSATION=$(touch /tmp/unsafe)", false)]
    [InlineData("BOOSTER_CONVERSATION=not-an-id", false)]
    public void ConversationOutputAcceptsOnlyUuid(string output, bool valid) => Assert.Equal(valid, MaintenanceConversation.ReadId(output) is not null);
}
