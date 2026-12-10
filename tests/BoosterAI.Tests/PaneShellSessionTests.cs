using System.Diagnostics;
using System.Text.RegularExpressions;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class PaneShellSessionTests
{
    private static void Until(PaneShellSession session, TerminalEmulator screen, Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(15))
        {
            session.Poll(screen);
            if (ready()) return;
            Thread.Sleep(20);
        }
        // Never print a local shell's prompt or output into CI logs.
        Assert.Fail("Timed out waiting for the terminal marker.");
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
        try { Assert.True(close.Wait(TimeSpan.FromSeconds(6)), "Closing a pane with unread output timed out."); }
        finally
        {
            if (!close.IsCompleted)
            {
                stopLeftovers();
                Assert.True(close.Wait(TimeSpan.FromSeconds(6)));
            }
        }
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void BashOwnsATtyAndReapsDetachedJobs(bool exitShell) => CheckLinuxShell(PaneShell.Bash, exitShell);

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
        var job = 0;
        try
        {
            session.Resize(95, 31);
            session.Send(" unset HISTFILE; printf '\\nHOME_%s\\n' \"$(test -t 0 && test \"$PWD\" = \"$HOME\" && echo ok)\"; stty size\r");
            Until(session, screen, () => screen.ScreenText().Contains("HOME_ok") && screen.ScreenText().Contains("31 95"));
            var childGate = shell == PaneShell.WSL ? PathMapping.ToWslPath(gate) : gate;
            var flood = "printf '\\nJOB_%d\\n' \"$$\"; while [ ! -e " + Launcher.Quote(childGate)
                + " ]; do sleep 0.02; done; exec yes FLOODING";
            session.Send(" seq 50; setsid sh -c " + Launcher.Quote(flood) + " &\r");
            Until(session, screen, () => Regex.IsMatch(screen.ScreenText(), @"JOB_\d+"));
            job = int.Parse(Regex.Match(screen.ScreenText(), @"JOB_(\d+)").Groups[1].Value);
            Assert.True(screen.ScrollbackCount > 0);
            Assert.True(IsJobAlive(shell, job));
            // A slow poll must not lose the PID marker behind the continuous output.
            File.WriteAllText(gate, "go");
            Until(session, screen, () => screen.ScreenText().Contains("FLOODING\nFLOODING"));
            if (exitShell)
            {
                session.Send("exit\r");
                Until(session, screen, () => session.Ended);
            }
            if (exitShell) session.Dispose();
            else
            {
                CloseDuringOutput(session, () => StopJob(shell, job));
            }
            Assert.True(owner.WaitForExit(3000));
            Assert.False(IsJobAlive(shell, job));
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
        try { Assert.True(helper.WaitForExit(5000)); return helper.ExitCode; }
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
                Until(session, screen, () => screen.ScreenText().Contains("HOME_" + Environment.MachineName, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                session.Send("if ((Get-Location).Path -eq $HOME) { Write-Host ('HOME_' + $Host.UI.RawUI.WindowSize.Width) }\r");
                Until(session, screen, () => screen.ScreenText().Contains("HOME_110"));
            }
            var flood = "Write-Host ('JOB_' + $PID); while (-not (Test-Path -LiteralPath '"
                + gate.Replace("'", "''") + "')) { Start-Sleep -Milliseconds 20 }; "
                + "$line = 'x' * 2048; while ($true) { [Console]::WriteLine($line) }";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(flood));
            session.Send("powershell.exe -NoProfile -EncodedCommand " + encoded + "\r");
            Until(session, screen, () => Regex.IsMatch(screen.ScreenText(), @"JOB_\d+"));
            child = Process.GetProcessById(int.Parse(Regex.Match(screen.ScreenText(), @"JOB_(\d+)").Groups[1].Value));
            Assert.False(child.HasExited);
            File.WriteAllText(gate, "go");
            Until(session, screen, () => screen.ScreenText().Contains(new string('x', 80)));
            CloseDuringOutput(session, () => { if (!child.HasExited) child.Kill(entireProcessTree: true); });
            Assert.True(owner.WaitForExit(3000));
            Assert.True(child.WaitForExit(3000));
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
