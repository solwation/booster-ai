using System.Diagnostics;
using Activity = BoosterAI.Activity;
using BoosterAI;
using Xunit;

public class CloseAllTests
{
    [Theory]
    [InlineData("claude", TabState.Running, Activity.Busy, false, true)]
    [InlineData("codex", TabState.Running, Activity.Idle, false, true)]
    [InlineData("agy", TabState.Running, Activity.Unknown, false, true)]
    [InlineData("claude", TabState.Running, Activity.Watching, true, false)]
    [InlineData("claude", TabState.CliExited, Activity.Idle, false, false)]
    [InlineData("codex", TabState.CliMissing, Activity.Unknown, false, false)]
    [InlineData(Catalog.ShellOnly, TabState.Running, Activity.Busy, false, false)]
    public void OnlyLivingAiGetsASaveTurn(string llm, TabState state, Activity activity, bool once, bool expected) =>
        Assert.Equal(expected, CloseAllLogic.NeedsSave(new TabConfig { Llm = llm, Orkester = once, NonInteractive = once }, state, activity));

    [Fact]
    public void PreviousExitIdleAndTurnDoneCannotFinishTheSaveTurn()
    {
        const string previous = "1 start pid=42 starttime=7\n2 cli-start\n3 idle\n4 turn-done\n5 cli-exit rc=0\n";
        Assert.False(CloseAllLogic.SaveTurnDone(TabLog.Parse(previous), "new"));
        var beginning = previous + "6 cli-start\n7 close-save token=new\n";
        Assert.False(CloseAllLogic.SaveTurnDone(TabLog.Parse(beginning), "new"));
        Assert.False(CloseAllLogic.SaveTurnDone(TabLog.Parse(beginning + "8 idle\n"), "new"));
        Assert.True(CloseAllLogic.SaveTurnDone(TabLog.Parse(beginning + "8 turn-done\n"), "new"));
        Assert.True(CloseAllLogic.SaveTurnDone(TabLog.Parse(beginning + "8 cli-exit rc=0\n"), "new"));
        Assert.False(CloseAllLogic.SaveTurnDone(TabLog.Parse(beginning + "8 cli-start\n9 cli-exit rc=0\n"), "new"));
    }

    [Fact]
    public void OnlyAnAdvertisedHandlerCanReceiveTheCleanCloseSignal()
    {
        Assert.False(TabLog.Parse("1 start pid=42 starttime=7\n").CanCloseCleanly);
        Assert.True(TabLog.Parse("1 start pid=42 starttime=7\n2 close-ready\n").CanCloseCleanly);
        Assert.DoesNotContain("kill -USR1", Launcher.CloseTabScript(42, 7));
        Assert.Contains("kill -USR1 42", Launcher.CloseTabScript(42, 7, exitCleanly: true));
    }

    [Fact]
    public void ClosingAfterAFailureReplacesTheErrorWithProgress()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig()] });
        var item = new ClosingTab(vm.Tabs[0]);
        item.Fail("permission denied");
        Assert.Equal("permission denied", item.Text);
        item.Phase = ClosePhase.Closing;
        Assert.Equal(Loc.Get("close.phase.Closing"), item.Text);
        item.Phase = ClosePhase.Closed;
        Assert.Equal(Loc.Get("close.phase.Closed"), item.Text);
    }

    [Fact]
    public void TimeoutHasAnExactBoundary()
    {
        var start = DateTime.UtcNow;
        Assert.False(CloseAllLogic.HasTimedOut(start, start.AddMinutes(10).AddTicks(-1)));
        Assert.True(CloseAllLogic.HasTimedOut(start, start.AddMinutes(10)));
    }

    [Theory]
    [InlineData("claude", "bs_stream claude --continue", "-p")]
    [InlineData("codex", "bs_run 'codex exec resume --last", "Stop now.")]
    [InlineData("agy", "bs_stream agy --continue", "-p")]
    [InlineData("aider", "bs_run 'aider --restore-chat-history", "Stop now.")]
    public void SavingContinuesWithANewPromptAndOwnMarker(string llm, string command, string argument)
    {
        var script = Launcher.SaveAndCloseScript(new TabConfig { Llm = llm, Directory = "/tmp/it's here", Orkester = true }, "token");
        Assert.Contains(command, script);
        Assert.Contains(argument, script);
        Assert.Contains("bs_cli && bs_ev close-save token='token'", script);
        Assert.Contains("commit and push", script);
        Assert.DoesNotContain("/orkester", script);
        Assert.DoesNotContain("dangerously", script);
        Assert.DoesNotContain(';', script);
    }

    [Fact]
    public void SaveContinuationMapsAWindowsDirectoryIntoWsl()
    {
        Assert.Equal("/mnt/c/Work/project", PathMapping.ToWslPath(@"C:\Work\project"));
        Assert.StartsWith("cd '/mnt/c/Work/project' &&", Launcher.SaveAndCloseScript(
            new TabConfig { Directory = @"C:\Work\project", Llm = "claude" }, "saved"));
    }

    [Fact]
    public void CancelRemovesOnlyPendingWorkAndKeepsAlreadyClosedTabsClosed()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig(), new TabConfig()] });
        vm.ShowSampleStatus();
        var operation = vm.PrepareCloseAll(sample: true);
        Assert.True(vm.IsClosingAll);
        operation.Cancel();
        Assert.False(vm.IsClosingAll);
        Assert.Equal(ClosePhase.Closed, operation.Tabs[1].Phase);
        Assert.Equal(ClosePhase.Saving, operation.Tabs[0].Phase);
    }

    [Theory]
    [InlineData("alive")]
    [InlineData("missing")]
    [InlineData("unavailable")]
    [InlineData("incomplete")]
    [InlineData("unreadable")]
    [InlineData("probe-error")]
    [InlineData("untracked")]
    public async Task FailedCloseObservesManualExitWithoutRetryingControl(string observation)
    {
        var root = Directory.CreateTempSubdirectory("booster-close-recovery-").FullName;
        CloseAllOperation? operation = null;
        try
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "codex" }] });
            var row = vm.Tabs[0];
            row.Session = new TabSession(root, DateTime.UtcNow);
            row.Track = row.Session.NewTrack()!;
            row.LaunchedAs = new TabConfig { Llm = "codex", Directory = root };
            var logPath = Path.Combine(row.Session.Directory, row.Track.Id + ".log");
            var pendingPath = Path.Combine(row.Session.Directory, row.Track.Id + ".next");
            File.WriteAllText(pendingPath, "preserve pending work");
            const string running = "1 start pid=424242 starttime=500\n2 cli-start\n";
            File.WriteAllText(logPath, observation == "incomplete" ? "1 start pid=424242\n" : running);
            if (observation == "unreadable") { File.Delete(logPath); Directory.CreateDirectory(logPath); }
            var track = row.Track;
            if (observation == "untracked") row.Track = null;
            operation = new CloseAllOperation([row], "Ubuntu", () => { }, liveness: () =>
            {
                if (observation == "probe-error") throw new IOException("process status unavailable");
                return observation == "unavailable" ? null : _ => observation == "alive" ? 500 : null;
            });
            var item = operation.Tabs[0];
            item.Fail("save manually");

            await operation.StartAsync();
            await operation.TickAsync();

            Assert.True(operation.Active);
            Assert.Equal(ClosePhase.Failed, item.Phase);
            Assert.Equal("save manually", item.Text);
            Assert.False(item.Requested);
            Assert.Equal("preserve pending work", File.ReadAllText(pendingPath));

            if (observation == "unreadable") Directory.Delete(logPath);
            row.Track = track;
            File.WriteAllText(logPath, running + "3 exit\n");
            await operation.TickAsync();

            Assert.Equal(ClosePhase.Closed, item.Phase);
            Assert.False(row.HasOpenTerminal);
            Assert.False(operation.Active);
            Assert.False(item.Requested);
            Assert.Equal("preserve pending work", File.ReadAllText(pendingPath));
        }
        finally { operation?.Cancel(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FailedCloseRecognizesAReusedPidWithoutControllingItsNewOwner()
    {
        var root = Directory.CreateTempSubdirectory("booster-close-reused-").FullName;
        CloseAllOperation? operation = null;
        try
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig()] });
            var row = vm.Tabs[0];
            row.Session = new TabSession(root, DateTime.UtcNow);
            row.Track = row.Session.NewTrack()!;
            File.WriteAllText(Path.Combine(row.Session.Directory, row.Track.Id + ".log"),
                "1 start pid=424242 starttime=500\n2 cli-start\n");
            operation = new CloseAllOperation([row], "Ubuntu", () => { }, liveness: () => _ => 501);
            operation.Tabs[0].Fail("save failed");

            await operation.StartAsync();

            Assert.Equal(ClosePhase.Closed, operation.Tabs[0].Phase);
            Assert.False(operation.Active);
            Assert.False(operation.Tabs[0].Requested);
        }
        finally { operation?.Cancel(); Directory.Delete(root, true); }
    }

    [LinuxFact]
    public void RealSaveScriptRunsTheContinuationAndLogsItsOwnExit()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-close").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "lib.sh"), TabSession.Lib);
            // A shell function stands in for the CLI: verify the arguments without contacting an AI service.
            var script = ". ./lib.sh . tab1\ncodex() { printf '%s\\n' \"$@\" > args; }\nexport -f codex\n"
                + Launcher.SaveAndCloseScript(new TabConfig { Llm = "codex", Directory = root }, "saved");
            var psi = new ProcessStartInfo("bash") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(script);
            TestShell.Configure(psi, root);
            using var p = Process.Start(psi)!;
            Assert.True(p.WaitForExit(30000));
            Assert.Equal(0, p.ExitCode);
            var args = File.ReadAllLines(Path.Combine(root, "args"));
            Assert.Equal(["exec", "resume", "--last", Launcher.SaveAndClosePrompt], args);
            var log = TabLog.Parse(File.ReadAllText(Path.Combine(root, "tab1.log")));
            Assert.True(CloseAllLogic.SaveTurnDone(log, "saved"));
            Assert.Equal(0, log.CliExit);
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, true); }
    }

    [Fact]
    public void CloseScriptChecksTheShellIdentityAndNeverTargetsTheTerminalServer()
    {
        var script = Launcher.CloseTabScript(4242, 12345);
        // The process reads go through bs_pstat / bs_kids (#635): /proc on Linux, ps and pgrep on macOS.
        Assert.StartsWith(Launcher.ProcShell, script);
        Assert.Contains("bs_start 4242)\" = 12345 ] || exit 0", script);
        Assert.Contains("bs_pstat 4242)", script);
        Assert.DoesNotContain("cut -d", script);
        Assert.Contains("kill -TERM -- -$g", script);
        Assert.Contains("$(bs_kids 4242)", script);
        Assert.Contains("kill -HUP 4242", script);
        Assert.Contains("bs_signal KILL", script);
        Assert.DoesNotContain("pkill", script);
        Assert.DoesNotContain("wt.exe", script);
    }

    [LinuxFact]
    public void RealCloseStopsTheRecordedShellButPreservesAnUnrelatedProcess()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-close-identity-").FullName;
        var psi = new ProcessStartInfo("bash") { ArgumentList = { "-c", "trap '' TERM HUP; sleep 60 & wait; while :; do :; done" }, RedirectStandardOutput = true, WorkingDirectory = root };
        TestShell.Configure(psi, root);
        using var shell = Process.Start(psi)!;
        using var unrelated = Process.Start("sleep", "60")!;
        try
        {
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{shell.Id}/stat"))!.Value;
            // An incorrect start time may belong to a reused PID and must do nothing.
            Launcher.RunTabControl(Launcher.CloseTabScript(shell.Id, start + 1), "Ubuntu");
            Assert.False(shell.HasExited);
            Launcher.RunTabControl(Launcher.CloseTabScript(shell.Id, start), "Ubuntu");
            Assert.True(shell.WaitForExit(30000));
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            if (!shell.HasExited) shell.Kill(entireProcessTree: true);
            shell.WaitForExit(5000);
            unrelated.Kill(entireProcessTree: true);
            unrelated.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }
    /// <summary>
    /// A loaded machine makes the shell's clean-exit trap slow (#617): the close waits for it instead of killing the shell
    /// after a fixed pause, yet a shell that ignores every close signal is still killed within the bound.
    /// </summary>
    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealCleanCloseWaitsForASlowExitTrapButStillKillsAStuckShell(bool stuck)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-close-wait-").FullName;
        // The trap busy-waits 0.8 s without child processes, as a starved shell would, then leaves a marker.
        var body = stuck
            ? "trap '' TERM HUP USR1; : > ready; while :; do sleep 0.05; done"
            : "trap 'e=$((${EPOCHREALTIME/[.,]/} + 800000)); while ((${EPOCHREALTIME/[.,]/} < e)); do :; done; : > cleaned; exit 0' HUP USR1; "
              + ": > ready; while :; do sleep 0.05; done";
        var psi = new ProcessStartInfo("bash") { ArgumentList = { "-c", body }, WorkingDirectory = root };
        TestShell.Configure(psi, root);
        using var shell = Process.Start(psi)!;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "ready")), 10000));
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{shell.Id}/stat"))!.Value;
            var clock = Stopwatch.StartNew();
            Launcher.RunTabControl(Launcher.CloseTabScript(shell.Id, start, exitCleanly: true), "Ubuntu");
            Assert.True(shell.WaitForExit(5000));
            if (stuck)
            {
                Assert.Equal(137, shell.ExitCode);
                Assert.InRange(clock.ElapsedMilliseconds, Launcher.CloseShellMilliseconds, 9000);
            }
            else
            {
                Assert.Equal(0, shell.ExitCode);
                Assert.True(File.Exists(Path.Combine(root, "cleaned")));
            }
        }
        finally
        {
            if (!shell.HasExited) shell.Kill(entireProcessTree: true);
            shell.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealPtyRunsQueuedSaveAfterStoppingTheOriginalCliThenClosesOnlyItsTab(bool stopBeforeChildStarts)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-close-pty").FullName;
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack()!;
        if (stopBeforeChildStarts)
        {
            // Hold the original foreground wrapper after it arms the TERM trap but before it starts a child.
            // The first TERM releases the gate and otherwise acts like the original no-op trap.
            const string gate = """
  if [ ! -e stop-gate ]; then
    trap ': > early-term' TERM
    : > stop-gate
    while [ ! -e early-term ]; do sleep 0.01; done
    trap : TERM
  fi
""";
            const string me = "  bs_me=${BASHPID:-$(exec sh -c 'echo \"$PPID\"')}\n";
            const string beforeChild = me + "  bs_hup_watch";
            var lib = File.ReadAllText(track.Lib);
            Assert.Contains(beforeChild, lib);
            File.WriteAllText(track.Lib, lib.Replace(beforeChild, $"{me}{gate}\n  bs_hup_watch"));
        }
        // Keep the save alive long enough to catch a stop retry that wrongly targets the new foreground group.
        var body = "codex() { if [ \"$1\" = exec ]; then printf '%s\\n' \"$@\" > saved-args; sleep 0.5; else : > original-started; sleep 60; fi; }\nexport -f codex\n"
            + Launcher.TabScript(new TabConfig { Llm = "codex", Directory = session.Directory }, track: track);
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic " + "'" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = Process.Start(psi)!;
        var logPath = Path.Combine(session.Directory, track.Id + ".log");
        var originalStarted = Path.Combine(session.Directory, "original-started");
        var earlyTerm = Path.Combine(session.Directory, "early-term");
        string State(int? pid = null)
        {
            var logText = File.Exists(logPath) ? File.ReadAllText(logPath) : "(missing)";
            var nextExists = File.Exists(Path.ChangeExtension(logPath, ".next"));
            var saveRan = File.Exists(Path.Combine(session.Directory, "saved-args"));
            string shellStat;
            try { shellStat = pid is { } id ? File.ReadAllText($"/proc/{id}/stat").Trim() : "(unknown)"; }
            catch (IOException) { shellStat = "(exited)"; }
            var pty = process.HasExited ? $"exited with {process.ExitCode}" : "running";
            return $"PTY {pty}; original CLI entered={File.Exists(originalStarted)}; early TERM={File.Exists(earlyTerm)}; "
                + $"queued save={nextExists}; saved arguments={saveRan}; shell stat={shellStat}\n{logText}";
        }
        try
        {
            TabLog? log = null;
            if (!SpinWait.SpinUntil(() => (log = session.ReadLog(track.Id))?.CliStarted == true || process.HasExited, 30000)
                || log?.CliStarted != true)
                Assert.Fail("The original CLI did not start. " + State());
            var pid = log!.Pid!.Value;
            var start = log.StartTime!.Value;
            var ready = stopBeforeChildStarts ? Path.Combine(session.Directory, "stop-gate") : originalStarted;
            if (!SpinWait.SpinUntil(() => File.Exists(ready) || process.HasExited, 30000) || !File.Exists(ready))
                Assert.Fail("The original CLI did not reach the expected startup stage. " + State(pid));
            const string token = "pty-save";
            session.QueueNext(track.Id, Launcher.SaveAndCloseScript(new TabConfig { Llm = "codex", Directory = session.Directory }, token));
            Launcher.RunTabControl(Launcher.StopTrackedForegroundScript(pid, start, queuedSave: (track, token)), "Ubuntu");
            bool SaveDone() => (log = session.ReadLog(track.Id)) is not null && CloseAllLogic.SaveTurnDone(log, token);
            if (!SpinWait.SpinUntil(() => SaveDone() || process.HasExited, 30000) || !SaveDone())
                Assert.Fail("The queued save did not finish. " + State(pid));
            Assert.Equal(0, log!.CliExit);
            Assert.Equal(stopBeforeChildStarts, File.Exists(earlyTerm));
            Assert.Equal(["exec", "resume", "--last", Launcher.SaveAndClosePrompt], File.ReadAllLines(Path.Combine(session.Directory, "saved-args")));
            Assert.True(log.CanCloseCleanly);
            Launcher.RunTabControl(Launcher.CloseTabScript(pid, start, exitCleanly: log.CanCloseCleanly), "Ubuntu");
            Assert.True(process.WaitForExit(30000));
            Assert.True(process.ExitCode == 0,
                $"PTY exit={process.ExitCode}, log={File.ReadAllText(Path.Combine(session.Directory, track.Id + ".log"))}");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    [LinuxFact]
    public void StopWaitsForTheCliToTakeTheForegroundInsteadOfFailing()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-stop-race").FullName;
        var pidFile = Path.Combine(root, "shell-pid");
        // The shell stays the foreground group for about 0.8 s (a builtin loop, as between bs_cli logging the start and the
        // CLI taking the terminal), then runs a foreground child; "; :" keeps bash from exec'ing it in place (#344).
        var body = $"echo $$ > {pidFile}; e=$((${{EPOCHREALTIME//[.,]/}}+800000)); while ((${{EPOCHREALTIME//[.,]/}} < e)); do :; done; sleep 60; :";
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = Process.Start(psi)!;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0, 10000));
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
            // The CLI has not taken the foreground yet: the stop waits for it instead of failing, then stops it.
            Launcher.RunTabControl(Launcher.StopTrackedForegroundScript(pid, start), "Ubuntu");
            Assert.True(process.WaitForExit(10000), "the foreground child was not stopped");
            // Nothing left to stop: the shell is gone, which is no failure either.
            Launcher.RunTabControl(Launcher.StopTrackedForegroundScript(pid, start), "Ubuntu");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("5 cli-exit rc=1\n")]
    [InlineData("5 denied tool=Bash\n6 cli-exit rc=0\n")]
    public async Task SaveFailureStaysFailedAndNeverForcesAutomatically(string outcomeLines)
    {
        var root = Directory.CreateTempSubdirectory("booster-close-savefail-").FullName;
        CloseAllOperation? operation = null;
        try
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude", Directory = root }] });
            var row = vm.Tabs[0];
            row.Session = new TabSession(root, DateTime.UtcNow);
            row.Track = row.Session.NewTrack()!;
            row.LaunchedAs = new TabConfig { Llm = "claude", Directory = root };
            row.LaunchedAt = DateTime.UtcNow;
            var logPath = Path.Combine(row.Session.Directory, row.Track.Id + ".log");
            operation = new CloseAllOperation([row], "Ubuntu", () => { }, liveness: () => pid => pid == 424242 ? 500L : null);
            var item = operation.Tabs[0];
            // Simulate a save turn that already started and finished with an error or denial.
            item.Requested = true;
            item.Phase = ClosePhase.Saving;
            File.WriteAllText(logPath,
                $"1 start pid=424242 starttime=500\n2 cli-start\n3 close-save token={item.Token}\n{outcomeLines}");

            await operation.StartAsync();
            Assert.Equal(ClosePhase.Failed, item.Phase);
            Assert.Equal(Loc.Get("close.saveFailed"), item.Text);
            Assert.False(operation.Forced);
            Assert.True(operation.Active);
            Assert.True(operation.CanForce);

            // Subsequent polls never auto-force or close the failed tab.
            await operation.TickAsync();
            Assert.Equal(ClosePhase.Failed, item.Phase);
            Assert.False(operation.Forced);
            Assert.True(operation.Active);
        }
        finally { operation?.Cancel(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ForcedCloseSkipsSaveTurnAndNeverQueuesSaveScript()
    {
        var root = Directory.CreateTempSubdirectory("booster-close-forced-").FullName;
        CloseAllOperation? operation = null;
        try
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude", Directory = root }] });
            var row = vm.Tabs[0];
            row.Session = new TabSession(root, DateTime.UtcNow);
            row.Track = row.Session.NewTrack()!;
            row.LaunchedAs = new TabConfig { Llm = "claude", Directory = root };
            row.LaunchedAt = DateTime.UtcNow;
            var logPath = Path.Combine(row.Session.Directory, row.Track.Id + ".log");
            var nextPath = Path.Combine(row.Session.Directory, row.Track.Id + ".next");
            // Use a non-existent PID (liveness reports alive only in mock, CloseTabScript exits 0 safely because /proc/<pid>/stat doesn't match).
            File.WriteAllText(logPath, "1 start pid=99999999 starttime=500\n2 cli-start\n");

            var scripts = new List<string>();
            operation = new CloseAllOperation([row], "Ubuntu", () => { },
                liveness: () => pid => pid == 99999999 ? 500L : null, force: true,
                runControl: s => scripts.Add(s));
            Assert.True(operation.Forced);
            Assert.False(operation.CanForce);

            await operation.StartAsync();
            var item = operation.Tabs[0];
            Assert.False(item.Requested);
            Assert.False(File.Exists(nextPath));
            Assert.Single(scripts);
            Assert.Contains("99999999", scripts[0]);
            Assert.Equal(ClosePhase.Closing, item.Phase);
            Assert.Equal(Loc.Get("close.forcing"), operation.Message);
        }
        finally { operation?.Cancel(); Directory.Delete(root, true); }
    }

}
