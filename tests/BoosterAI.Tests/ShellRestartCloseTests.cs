using System.Diagnostics;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #423: a tab restarted in place to Skal, or whose CLI ended into bs_shell's idle child, restarts once (the shell's start is its
/// cli-start), closes when it is unticked and never loops between a restart that waits for a cli-start and a close.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ShellRestartCloseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-shell-restart-" + Guid.NewGuid().ToString("N"));

    public ShellRestartCloseTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private static readonly TabTrack Track = new("/tmp/s/tab-lib.sh", "/tmp/s", "tab1");

    [Fact]
    public void AnInPlaceRestartToSkalLogsTheShellsStartAndEnd()
    {
        var script = Launcher.RestartScript(new TabConfig { Llm = Catalog.ShellOnly, Directory = "~/atlas" }, Track, resume: false);
        // Like a tab started as Skal: the shell runs under bs_run, and its start is the cli-start the restart waits for.
        Assert.Contains(Accounts.ResetCommand + " && (bs_cli 2>/dev/null || true) && { bs_run 'bash' || true\n} && (bs_done 0 2>/dev/null || true)", script);
        Assert.DoesNotContain(";", script);
        Assert.DoesNotContain("bs_update", script);
    }

    /// <summary>The incident's row (#423): agy ended, the tab was restarted in place to Skal, and its shell waits in bs_shell's idle child.</summary>
    private (MainViewModel Vm, TabViewModel Row, TabSession Session) ExitedIntoIdleShell(string launched)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = launched, Directory = "~/atlas", Enabled = true }] });
        var row = vm.Tabs[0];
        var session = new TabSession(Path.Combine(_root, "sessions-" + Guid.NewGuid().ToString("N")), DateTime.Now);
        row.LaunchedAs = row.ToConfig(forLaunch: true);
        row.Session = session;
        row.Track = session.NewTrack();
        row.ShellPid = 4_000_100;
        row.SetState(TabState.CliExited, 0);
        return (vm, row, session);
    }

    [Theory]
    [InlineData("agy")]
    [InlineData(Catalog.ShellOnly)]
    public void UntickingATabWhoseShellOutlivedItsCliClosesIt(string launched)
    {
        var (vm, row, _) = ExitedIntoIdleShell(launched);
        try
        {
            Assert.Equal(UntickOutcome.Closing, row.RequestUntick());
            Assert.False(row.Enabled);
            var op = Assert.Single(vm.TabCloses);
            Assert.Same(row, Assert.Single(op.Tabs).Tab);
            Assert.True(row.IsClosing);
        }
        finally { foreach (var op in vm.TabCloses.ToList()) op.Cancel(); }
    }

    [Fact]
    public void ClosingARestartingTabEndsTheRestartInsteadOfReportingItAndRestartingAgain()
    {
        var (vm, row, session) = ExitedIntoIdleShell(Catalog.ShellOnly);
        // A restart BoosterAI queued and waits for (the retry of the incident's "did not get through").
        session.QueueNext(row.TrackId!, "true");
        row.QueuedRestart(2000);
        row.BeginRestart(TabViewModel.RestartInPlaceLimit, 2000, DateTime.UtcNow);
        Assert.True(row.Restarting);
        try
        {
            Assert.Equal(UntickOutcome.Closing, row.RequestUntick());
            Assert.True(row.IsClosing);
            Assert.False(row.Restarting);
            Assert.False(row.RestartQueued);
            Assert.False(row.CanRestart);
            // The closed tab is no restart that failed: no error that offers to start it again.
            var closed = TabLog.Parse("1000 start pid=1 starttime=2\n2000 cli-start\n3000 cli-exit rc=0\n3001 next-start\n3002 restart-ready\n4000 exit\n");
            Assert.Equal(RestartProgress.None, vm.AdvanceRestart(row, TabState.Closed, closed, DateTime.UtcNow + TimeSpan.FromMinutes(1)));
            Assert.False(vm.Error.IsVisible);
            // ↻ and its retry wait while the tab closes.
            var track = row.Track;
            vm.Restart(row);
            Assert.False(row.Restarting);
            Assert.Same(track, row.Track);
        }
        finally { foreach (var op in vm.TabCloses.ToList()) op.Cancel(); }
    }

    /// <summary>
    /// A real tab whose fake codex ends into bs_shell's idle child. <paramref name="restartToShell"/>: the incident, a restart in place to
    /// Skal (BoosterAI's retry after the first one ran), which must log its cli-start. An untick or the shell's exit closes the tab.
    /// </summary>
    [LinuxTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task RealPtyTabCanRestartToSkalAndClose(bool restartToShell, bool untick)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-skal-close").FullName;
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack()!;
        var tab = new TabConfig { Name = "Atlas", Llm = "codex", Directory = session.Directory };
        var body = "codex() { :; }\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        var home = TestShell.Configure(psi, root);
        if (!restartToShell)
            // Bash's ordinary readline prompt can exit on HUP without executing its trap. A builtin read lets the fixture record it.
            File.WriteAllText(Path.Combine(home, ".bashrc"),
                "trap ': > \"$BS_IDLE_FILE.hup\"; exit 0' HUP\nPROMPT_COMMAND=': > \"$BS_IDLE_FILE.ready\"; read -r line'\n");
        using var process = Process.Start(psi)!;
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        var logPath = Path.Combine(session.Directory, track.Id + ".log");
        string Log() => File.Exists(logPath) ? File.ReadAllText(logPath) : "(no log)";
        CloseAllOperation? close = null;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { CliExit: 0, CanRestartExited: true }, 30000), Log());
            var idleFile = Path.Combine(session.Directory, track.Id + ".next.idle");
            Assert.True(SpinWait.SpinUntil(() => File.Exists(idleFile), 30000), "idle shell never became ready\n" + Log());
            if (!restartToShell)
                Assert.True(SpinWait.SpinUntil(() => File.Exists(idleFile + ".ready"), 5000), "idle shell never showed its prompt\n" + Log());
            var original = session.ReadLog(track.Id)!;
            var vm = new MainViewModel(new AppConfig { Tabs = [tab], AutoUpdateClis = false, TabStatusChannel = false, ShowTabLogo = false });
            var row = vm.Tabs[0];
            row.LaunchedAs = tab;
            row.Track = track;
            row.Session = session;
            row.LaunchedAt = DateTime.UtcNow;
            row.SetState(TabState.CliExited, 0);
            row.RefreshInputState(original, null);
            if (restartToShell)
            {
                row.LaunchedAs = new TabConfig { Name = "Atlas", Llm = Catalog.ShellOnly, Directory = session.Directory };
                vm.Restart(row);
                Assert.True(row.Restarting);
                // The shell's start completes the restart (#423): before, no cli-start came and the restart timed out.
                Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { CliExit: null, CliStartAt: { } s } && s != original.CliStartAt, 30000), Log());
                var log = session.ReadLog(track.Id)!;
                Assert.Equal(original.Pid, log.Pid);
                var state = TabStatus.Evaluate(log, TimeSpan.Zero, TabSession.Liveness("Ubuntu"));
                Assert.Equal(TabState.Running, state);
                Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, state, log, DateTime.UtcNow));
                Assert.False(row.Restarting);
                row.SetState(state, null);
                row.RefreshInputState(log, null);
            }
            if (untick)
            {
                Assert.Equal(UntickOutcome.Closing, row.RequestUntick());
                close = Assert.Single(vm.TabCloses);
            }
            else
            {
                await process.StandardInput.WriteLineAsync("exit 7");
                await process.StandardInput.FlushAsync();
            }
            Assert.True(process.WaitForExit(15000), "the tab did not close\n" + Log());
            Assert.True(session.ReadLog(track.Id)!.Exited, Log());
            if (!restartToShell) Assert.True(File.Exists(idleFile + ".hup"), Log());
            if (close is not null)
            {
                // The shell can write exit before the controller process finishes its cleanup.
                var elapsed = Stopwatch.StartNew();
                while (close.Active && elapsed.Elapsed < TimeSpan.FromSeconds(10))
                {
                    await close.TickAsync();
                    if (close.Active) await Task.Delay(25);
                }
                Assert.Equal(ClosePhase.Closed, Assert.Single(close.Tabs).Phase);
                Assert.False(row.HasOpenTerminal);
            }
            else Assert.Equal(0, session.ReadLog(track.Id)!.CliExit);
            Assert.False(vm.Error.IsVisible);
            // One restart ran, once: no loop of restarts.
            Assert.Equal(restartToShell ? 1 : 0, File.ReadAllLines(logPath).Count(l => l.Contains(" next-start")));
        }
        finally
        {
            if (close is { Active: true }) close.Cancel();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }
}
