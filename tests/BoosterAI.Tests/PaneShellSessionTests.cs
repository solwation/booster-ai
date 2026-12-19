using System.Diagnostics;
using System.Text.RegularExpressions;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class PaneShellSessionTests
{
    // Upper bound for shells, jobs and closes to finish. Every wait polls for its condition and returns as soon as it holds,
    // so the bound only matters on a starved machine (parallel test runs, #480); something left running still fails.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static void Until(PaneShellSession session, TerminalEmulator screen, Func<bool> ready, string step)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < Limit)
        {
            session.Poll(screen);
            if (ready()) return;
            Thread.Sleep(20);
        }
        // Never print a local shell's prompt or output into CI logs.
        Assert.Fail($"Timed out after {Limit} waiting for the terminal marker: {step}.");
    }

    private static void Exited(Process process, string step) =>
        Assert.True(process.WaitForExit(Limit), $"{step}: process {process.Id} still running after {Limit}.");

    private static void Eventually(Func<bool> done, string step)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < Limit, $"{step}: not true after {Limit}.");
            Thread.Sleep(20);
        }
    }

    private static void Clean(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
        finally { process.Dispose(); }
    }

    // Stop reading before closing. A blocked PTY writer must not tie up the window's UI thread.
    private static void CloseDuringOutput(PaneShellSession session, Action stopLeftovers)
    {
        Thread.Sleep(350);
        var close = Task.Run(session.Dispose);
        try { Assert.True(close.Wait(Limit), "Closing a pane with unread output timed out."); }
        finally
        {
            if (!close.IsCompleted)
            {
                stopLeftovers();
                Assert.True(close.Wait(Limit), "Closing a pane timed out even after its leftovers were stopped.");
            }
        }
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void BashOwnsATtyAndReapsDetachedJobs(bool exitShell) => CheckLinuxShell(PaneShell.Bash, exitShell);

    // A relay that ignores EOF on its control pipe and has a child of its own, like a shell whose job will not end (#506).
    private static (PaneShellSession Session, Process Owner, int Child) StuckRelay()
    {
        var relay = Process.Start(Prerequisites.Hidden("/bin/sh", ["-c", "sleep 600; :"]))!;
        var owner = Process.GetProcessById(relay.Id);
        var session = PaneShellSession.ForRelay(relay);
        var children = $"/proc/{owner.Id}/task/{owner.Id}/children";
        var child = 0;
        try
        {
            Eventually(() => File.Exists(children) && int.TryParse(File.ReadAllText(children).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out child),
                "stuck relay's child started");
            return (session, owner, child);
        }
        catch
        {
            CleanStuck(session, owner, child);
            throw;
        }
    }

    private static void CleanStuck(PaneShellSession session, Process owner, int child)
    {
        try { session.Dispose(); }
        finally
        {
            try { Clean(owner); }
            finally { if (child != 0 && Directory.Exists("/proc/" + child)) Clean(Process.GetProcessById(child)); }
        }
    }

    // Gone, a zombie, exiting (PF_EXITING) or with SIGKILL pending: a kill has been sent and nothing can undo it.
    private static bool Killed(int pid)
    {
        string stat, status;
        try
        {
            stat = File.ReadAllText($"/proc/{pid}/stat");
            status = File.ReadAllText($"/proc/{pid}/status");
        }
        catch (IOException) { return true; }
        // Fields after the command name, which may contain spaces: state, ppid, pgrp, session, tty, tpgid, flags.
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        if (fields[0] is "Z" or "X" or "x" || (uint.Parse(fields[6]) & 0x4) != 0) return true;
        const ulong sigkill = 1UL << 8;
        return status.Split('\n').Any(line => (line.StartsWith("SigPnd:") || line.StartsWith("ShdPnd:"))
            && (Convert.ToUInt64(line[7..].Trim(), 16) & sigkill) != 0);
    }

    [LinuxFact]
    public void ClosingAPaneDoesNotWaitForARelayThatIgnoresEof()
    {
        var (session, owner, child) = StuckRelay();
        try
        {
            var screen = new TerminalEmulator(80, 24);
            var clock = Stopwatch.StartNew();
            session.Dispose();
            clock.Stop();
            // The switch itself must not wait for the relay (the old close blocked the UI thread for 3 s); 50 ms is typical,
            // the bound leaves room for a loaded CI machine and still fails a wait anywhere near CloseWait.
            Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"Closing the pane took {clock.ElapsedMilliseconds} ms.");
            Assert.False(owner.HasExited);
            // A closed pane never reads into, or writes to, an emulator again.
            var version = screen.Version;
            Assert.False(session.Poll(screen));
            Assert.False(session.Send("x"));
            Assert.Equal(version, screen.Version);
            // The background close kills the tree after its wait.
            Assert.True(session.Closed.Wait(Limit), "The background close did not finish.");
            Exited(owner, "stuck relay after the background close");
            Eventually(() => !Directory.Exists("/proc/" + child), "stuck relay's child after the background close");
        }
        finally { CleanStuck(session, owner, child); }
    }

    [LinuxFact]
    public async Task AppExitKillsAStuckRelayInsteadOfLeavingIt()
    {
        var (closing, closingOwner, closingChild) = StuckRelay();
        try
        {
            var (open, openOwner, openChild) = StuckRelay();
            try
            {
                // One pane is already closing and the other is still open.
                var clock = Stopwatch.StartNew();
                closing.Dispose();
                PaneShellSession.CloseAll([closing, open], TimeSpan.FromMilliseconds(200));
                clock.Stop();
                // CloseAll itself must have killed both trees: check that before the close fallback (CloseWait after each
                // Dispose) could have. Only this synchronous call is timed; the closes' bookkeeping runs on the thread pool,
                // which a loaded full run can starve for seconds (#633), so it gets the general bound below instead. The kill
                // itself follows each process's own child list: Process.Kill(entireProcessTree) lists every process on the
                // machine several times per tree, which took seconds per pane under load and failed this bound (#680).
                Assert.True(clock.Elapsed < PaneShellSession.CloseWait, $"CloseAll took {clock.ElapsedMilliseconds} ms.");
                foreach (var pid in new[] { closingOwner.Id, closingChild, openOwner.Id, openChild })
                    Assert.True(Killed(pid), $"Process {pid} was neither killed nor gone when CloseAll returned.");
                await Task.WhenAll(closing.Closed, open.Closed).WaitAsync(Limit);
                Assert.True(closingOwner.HasExited, "The closing relay survived app exit.");
                Assert.True(openOwner.HasExited, "The open relay survived app exit.");
                Eventually(() => !Directory.Exists("/proc/" + closingChild) && !Directory.Exists("/proc/" + openChild), "relay children after exit");
            }
            finally { CleanStuck(open, openOwner, openChild); }
        }
        finally { CleanStuck(closing, closingOwner, closingChild); }
    }

    [Fact]
    public void WslStartsPythonInTheConfiguredDistributionAndHome()
    {
        Assert.Equal(["-d", "Example Distro", "--cd", "~", "--exec", "/usr/bin/python3", "-I", "-c", "example", "wsl"],
            PaneShellSession.WslArguments("Example Distro", ["-I", "-c", "example", "wsl"]));
    }

    private static string TestDistro => Environment.GetEnvironmentVariable("BOOSTERAI_TEST_WSL_DISTRO") ?? "Ubuntu";

    // Hosted Windows runners have no distro. This opt-in runs against a real local WSL installation.
    [WslPaneFact]
    public void WindowsWslOwnsATtyAndReapsDetachedJobs() => CheckLinuxShell(PaneShell.WSL, false);

    private static void CheckLinuxShell(PaneShell shell, bool exitShell)
    {
        using var session = PaneShellSession.Start(shell, TestDistro);
        using var owner = Process.GetProcessById(session.ProcessId);
        var screen = new TerminalEmulator(95, 31);
        var gateRoot = Directory.CreateTempSubdirectory("booster-pane-gate").FullName;
        var gate = Path.Combine(gateRoot, "flood");
        var exitFile = Path.Combine(gateRoot, "exit");
        var job = 0;
        try
        {
            session.Resize(95, 31);
            session.Send(" unset HISTFILE; printf '\\nHOME_%s\\n' \"$(test -t 0 && test \"$PWD\" = \"$HOME\" && echo ok)\"; stty size\r");
            Until(session, screen, () => screen.ScreenText().Contains("HOME_ok") && screen.ScreenText().Contains("31 95"), "shell in home with a 95x31 tty");
            var childGate = shell == PaneShell.WSL ? PathMapping.ToWslPath(gate) : gate;
            var flood = "printf '\\nJOB_%d\\n' \"$$\"; while [ ! -e " + Launcher.Quote(childGate)
                + " ]; do sleep 0.02; done; exec yes FLOODING";
            session.Send(" seq 50; setsid sh -c " + Launcher.Quote(flood) + " &\r");
            Until(session, screen, () => Regex.IsMatch(screen.ScreenText(), @"JOB_\d+"), "detached job pid");
            job = int.Parse(Regex.Match(screen.ScreenText(), @"JOB_(\d+)").Groups[1].Value);
            Assert.True(screen.ScrollbackCount > 0);
            Assert.True(IsJobAlive(shell, job));
            if (exitShell)
            {
                // Arm the shell's exit before the flood. Typed during the flood, every echoed key and the login shell's
                // "logout" would wait for room in a PTY the job keeps full, so the exit's timing depended on how fast the
                // test drains output (about 15 s on a loaded machine, #633). Waiting on a file and then replacing the
                // shell writes nothing to the terminal, so the shell ends as soon as the gate opens.
                var exitGate = shell == PaneShell.WSL ? PathMapping.ToWslPath(exitFile) : exitFile;
                session.Send(" printf '\\nEXIT_%s\\n' armed; while [ ! -e " + Launcher.Quote(exitGate) + " ]; do sleep 0.02; done; exec true\r");
                Until(session, screen, () => screen.ScreenText().Contains("EXIT_armed"), "shell waiting to exit");
            }
            // A slow poll must not lose the PID marker behind the continuous output.
            File.WriteAllText(gate, "go");
            Until(session, screen, () => screen.ScreenText().Contains("FLOODING\nFLOODING"), "detached job output");
            if (exitShell)
            {
                File.WriteAllText(exitFile, "go");
                Until(session, screen, () => session.Ended, "session end after the shell exited");
            }
            if (exitShell) session.Dispose();
            else
            {
                CloseDuringOutput(session, () => StopJob(shell, job));
            }
            Exited(owner, "pane relay after close");
            // A tree kill (the relay's slow-exit fallback) leaves the job a zombie for init to reap; wait for that.
            Eventually(() => !IsJobAlive(shell, job), "detached job reaped after close");
        }
        finally
        {
            try { session.Dispose(); }
            finally
            {
                if (!owner.HasExited) owner.Kill(entireProcessTree: true);
                owner.WaitForExit();
                if (job != 0 && IsJobAlive(shell, job)) StopJob(shell, job);
                TestFolder.Delete(gateRoot);
            }
        }
    }

    private static void StopJob(PaneShell shell, int job)
    {
        if (shell == PaneShell.Bash) Clean(Process.GetProcessById(job));
        else RunWsl(["/bin/kill", "-KILL", job.ToString()]);
    }

    private static bool IsJobAlive(PaneShell shell, int job) => shell == PaneShell.Bash
        ? Directory.Exists("/proc/" + job) : RunWsl(["/usr/bin/test", "-e", "/proc/" + job]) == 0;

    private static int RunWsl(string[] args)
    {
        var helper = Process.Start(Prerequisites.Hidden("wsl.exe", ["-d", TestDistro, "--exec", ..args]))!;
        try { Exited(helper, "wsl.exe helper"); return helper.ExitCode; }
        finally { Clean(helper); }
    }

    [WindowsPaneTheory]
    [InlineData("CMD")]
    [InlineData("PowerShell")]
    public void NativeConPtyStartsInWindowsHomeAndClosesChildJob(string name)
    {
        var shell = Enum.Parse<PaneShell>(name);
        using var session = PaneShellSession.Start(shell, TestDistro);
        using var owner = Process.GetProcessById(session.ProcessId);
        Process? child = null;
        var screen = new TerminalEmulator(110, 30);
        var gateRoot = Directory.CreateTempSubdirectory("booster-conpty-gate").FullName;
        var gate = Path.Combine(gateRoot, "flood");
        try
        {
            session.Resize(110, 30);
            screen.Reply += answer => session.Send(answer);
            // Verify evaluated values, not the echoed commands, and start an owned long-lived child.
            if (shell == PaneShell.CMD)
            {
                session.Send("if /I \"%CD%\"==\"%USERPROFILE%\" echo HOME_%COMPUTERNAME%\r");
                Until(session, screen, () => screen.ScreenText().Contains("HOME_" + Environment.MachineName, StringComparison.OrdinalIgnoreCase), "CMD in home");
            }
            else
            {
                session.Send("if ((Get-Location).Path -eq $HOME) { Write-Host ('HOME_' + $Host.UI.RawUI.WindowSize.Width) }\r");
                Until(session, screen, () => screen.ScreenText().Contains("HOME_110"), "PowerShell in home at 110 columns");
            }
            var flood = "Write-Host ('JOB_' + $PID); while (-not (Test-Path -LiteralPath '"
                + gate.Replace("'", "''") + "')) { Start-Sleep -Milliseconds 20 }; "
                + "$line = 'x' * 2048; while ($true) { [Console]::WriteLine($line) }";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(flood));
            session.Send("powershell.exe -NoProfile -EncodedCommand " + encoded + "\r");
            Until(session, screen, () => Regex.IsMatch(screen.ScreenText(), @"JOB_\d+"), "child job pid");
            child = Process.GetProcessById(int.Parse(Regex.Match(screen.ScreenText(), @"JOB_(\d+)").Groups[1].Value));
            Assert.False(child.HasExited);
            File.WriteAllText(gate, "go");
            Until(session, screen, () => screen.ScreenText().Contains(new string('x', 80)), "child job output");
            CloseDuringOutput(session, () => { if (!child.HasExited) child.Kill(entireProcessTree: true); });
            Exited(owner, "console shell after close");
            Exited(child, "child job after close");
        }
        finally
        {
            try { session.Dispose(); }
            finally
            {
                Clean(child);
                if (!owner.HasExited) owner.Kill(entireProcessTree: true);
                owner.WaitForExit();
                TestFolder.Delete(gateRoot);
            }
        }
    }
}

public sealed class WslPaneFactAttribute : FactAttribute
{
    public WslPaneFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("BOOSTERAI_TEST_WSL_PANE") != "1")
            Skip = "Requires Windows with a configured WSL distro and BOOSTERAI_TEST_WSL_PANE=1.";
    }
}

public sealed class WindowsPaneTheoryAttribute : TheoryAttribute
{
    public WindowsPaneTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires native Windows ConPTY.";
    }
}
