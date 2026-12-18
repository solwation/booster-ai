using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// A test that runs a real Unix shell or pseudo-terminal fixture on Linux and on macOS (#635), and is skipped on Windows,
/// whose suite never reaches WSL. The macOS CI run (macos-tests.yml) runs these against the real BSD tools and bash 3.2.
/// </summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public const string Reason = "Unix only: it runs a real bash, ps and python3 pseudo-terminal fixture. The Linux and macOS test runs cover it.";
    public UnixFactAttribute() => Skip = OperatingSystem.IsWindows() ? Reason : null;
}

/// <summary>
/// The embedded terminal and hidden tabs on macOS (#635): the windowless PTY host, tab-lib.sh with BSD tools and without /proc,
/// the process reads of the tab-control scripts (bs_pstat, bs_kids) and libproc's start time. On Linux the BSD paths are taken
/// on purpose (BS_PROC_PS=1, a date without %N and a script that is not util-linux), so both runs check the same logic.
/// </summary>
[Collection(ConfigFileCollection.Name)] // real PTY timing: never next to the parallel CPU-heavy classes
public sealed class MacPtyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-macpty").FullName;

    public void Dispose()
    {
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false, "/usr/bin/python3", false, true)]
    [InlineData(false, null, true, false)]
    [InlineData(true, null, true, false)]
    // macOS's /usr/bin/python3 is a stub that offers the Command Line Tools until they are installed.
    [InlineData(true, Launcher.MacPythonStub, false, false)]
    [InlineData(true, Launcher.MacPythonStub, true, true)]
    [InlineData(true, "/opt/homebrew/bin/python3", false, true)]
    public void AHiddenStartNeedsARealPython(bool macOS, string? python3, bool developerTools, bool usable) =>
        Assert.Equal(usable, Launcher.HeadlessPythonUsable(macOS, python3, developerTools));

    [Fact]
    public void MacStartsHiddenTabsInTheHostAndVisibleOnesInTerminal()
    {
        Assert.True(Launcher.MacStartsHeadless(hidden: true, canRunHeadless: true));
        Assert.False(Launcher.MacStartsHeadless(hidden: false, canRunHeadless: true));
        Assert.False(Launcher.MacStartsHeadless(hidden: true, canRunHeadless: false));
    }

    [Fact]
    public void HooksDateTheirLinesWithoutGnuDateOnMacOS()
    {
        Assert.Equal("$(date +%s%3N)", TabSession.NowMsCommand(macOS: false));
        Assert.DoesNotContain("%3N", TabSession.NowMsCommand(macOS: true));
        Assert.Equal("base64 -w0", TabSession.Base64LineCommand(macOS: false));
        Assert.DoesNotContain("-w", TabSession.Base64LineCommand(macOS: true));
    }

    [Fact]
    public void LibprocsBsdInfoGivesTheStartTimeAndAZombieIsGone()
    {
        var info = new byte[MacProcess.BsdInfoSize];
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(MacProcess.StatusOffset), 2); // SRUN
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(MacProcess.StartOffset), 1_797_000_123);
        Assert.Equal(1_797_000_123L, MacProcess.ParseStartTime(info));
        Assert.Null(MacProcess.ParseStartTime(info.AsSpan(0, MacProcess.BsdInfoSize - 1)));
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(MacProcess.StatusOffset), MacProcess.Zombie);
        Assert.Null(MacProcess.ParseStartTime(info));
        if (OperatingSystem.IsMacOS())
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.InRange(MacProcess.StartTime(Environment.ProcessId)!.Value, now - 3 * 3600, now);
        }
        else Assert.Null(MacProcess.StartTime(Environment.ProcessId));
    }

    /// <summary>macOS's clock and base64 commands print epoch-ms and one line on this system.</summary>
    [UnixFact]
    public void TheMacOSClockAndBase64CommandsRun()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (ms, _) = Bash("echo " + TabSession.NowMsCommand(macOS: true));
        Assert.Matches("^[0-9]{13}$", ms.Trim());
        Assert.InRange(long.Parse(ms.Trim(), CultureInfo.InvariantCulture), before - 2000, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000);
        var (b64, _) = Bash("head -c 300 /dev/zero | " + TabSession.Base64LineCommand(OperatingSystem.IsMacOS()) + " && echo");
        Assert.Equal(Convert.ToBase64String(new byte[300]) + "\n", b64);
    }

    /// <summary>
    /// bs_pstat's ps line has /proc's shape: parent, process group and terminal group in fields 4, 5 and 8, and the start in
    /// epoch seconds in field 22, which libproc gives on macOS; bs_kids lists the children. On Linux it matches /proc's line.
    /// </summary>
    [UnixFact]
    public void BsPstatReadsAProcessWithoutProc()
    {
        var (output, _) = Bash(Launcher.ProcShell + "sleep 30 &\nk=$!\nbs_pstat $$\ncat /proc/$$/stat 2>/dev/null || echo none\necho $k\nbs_kids $$\nbs_pstat $PPID\nkill $k", ps: true);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var f = lines[0].Split(' ');
        Assert.Equal(22, f.Length);
        Assert.Equal("(p)", f[1]);
        Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), f[3]);
        Assert.Matches("^[RS]$", f[2]);
        var start = long.Parse(f[21], CultureInfo.InvariantCulture);
        Assert.InRange(start, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        if (OperatingSystem.IsLinux())
        {
            var proc = lines[1][(lines[1].LastIndexOf(')') + 2)..].Split(' ');
            Assert.Equal((proc[1], proc[2]), (f[3], f[4]));
            // No foreground group: /proc says -1 and BSD ps 0; the scripts only act on one above 0.
            Assert.Equal(int.Parse(proc[5], CultureInfo.InvariantCulture) > 0, int.Parse(f[7], CultureInfo.InvariantCulture) > 0);
        }
        else
        {
            // The bash above has exited by now; its parent, this test host, is still alive for libproc to read (#635).
            var host = lines[^1].Split(' ');
            Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), host[0]);
            Assert.Equal(long.Parse(host[21], CultureInfo.InvariantCulture), MacProcess.StartTime(Environment.ProcessId));
        }
        Assert.Contains(lines[2], lines[3..^1]);
    }

    /// <summary>
    /// A hidden tab end to end, as on macOS: the windowless host starts the tab script, tab-lib.sh logs the shell with a start time
    /// in epoch seconds (no /proc), bs_pty runs without util-linux script and mirrors the CLI, keys and a held size reach the CLI
    /// through the mirror, and the close script stops everything under the host.
    /// </summary>
    [UnixFact]
    public void AHiddenTabRunsMirrorsAndClosesWithoutProcOrGnuTools()
    {
        if (!Launcher.OnPath("python3") || !Launcher.OnPath("pgrep")) return;
        var bin = Path.Combine(_root, "shell-bin");
        Directory.CreateDirectory(bin);
        if (OperatingSystem.IsLinux())
        {
            // BSD stand-ins: a date that knows no %N, and a script without util-linux's options.
            Executable(Path.Combine(bin, "date"), "#!/bin/sh\nif [ $# = 1 ]; then case \"$1\" in *%3N*) set -- \"$(printf '%s' \"$1\" | sed 's/%3N/3N/')\" ;; esac; fi\nexec /bin/date \"$@\"\n");
            Executable(Path.Combine(bin, "script"), "#!/bin/sh\necho 'script: illegal option -- -' >&2\nexit 1\n");
        }
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        var track = session.NewTrack(headless: true)!;
        var tab = new TabConfig { Llm = "codex", Directory = session.Directory };
        var stub = "codex() { echo stub-ready\nwhile IFS= read -r l\ndo\nif [ \"$l\" = size ]\nthen echo \"sz:$(stty size)\"\nelse echo \"got:$l\"\nfi\ndone\n}\nexport -f codex\n";
        var call = Launcher.HeadlessCommands([tab], null, [track])[0];
        var psi = new ProcessStartInfo(call.Exe) { UseShellExecute = false };
        foreach (var a in call.Args.Take(3)) psi.ArgumentList.Add(a);
        foreach (var a in new[] { "bash", "--noprofile", "--norc", "-ic", stub + Launcher.TabScript(tab, track: track) }) psi.ArgumentList.Add(a);
        TestShell.Configure(psi, _root, bin);
        if (OperatingSystem.IsLinux()) psi.Environment["BS_PROC_PS"] = "1";
        using var host = Process.Start(psi)!;
        var tree = new HashSet<int>();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id) is { } m && Text(m).Contains("stub-ready"), 30000), Log(session, track));
            var log = session.ReadLog(track.Id)!;
            var shell = log.Pid!.Value;
            // The start time is epoch seconds from ps (no /proc clock ticks), and libproc agrees on macOS.
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.InRange(log.StartTime!.Value, now - 60, now + 1);
            if (OperatingSystem.IsMacOS()) Assert.Equal(log.StartTime, TabSession.Liveness("")!(shell));
            // Without util-linux script there is no output timing, but the mirror is there.
            Assert.Equal(1, log.MirrorProtocol);
            Assert.False(File.Exists(Path.Combine(session.Directory, track.Id + ".timing")));
            using var mirror = session.Mirror(track.Id)!;
            Assert.Equal((Launcher.HeadlessColumns, Launcher.HeadlessRows), (mirror.ReadHeader()!.Cols, mirror.ReadHeader()!.Rows));
            mirror.KeepAlive();
            Assert.True(mirror.SendText("hello\r"));
            Assert.True(SpinWait.SpinUntil(() => Text(mirror).Contains("got:hello"), 10000), Text(mirror));
            mirror.SetSize(100, 28);
            Assert.True(SpinWait.SpinUntil(() => mirror.ReadHeader() is { Cols: 100, Rows: 28, Held: true }, 10000));
            Assert.True(mirror.SendText("size\r"));
            Assert.True(SpinWait.SpinUntil(() => Text(mirror).Contains("sz:28 100"), 10000), Text(mirror));

            Collect(host.Id, tree);
            Assert.Contains(shell, tree);
            var close = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardError = true };
            close.ArgumentList.Add("-c");
            close.ArgumentList.Add(Launcher.CloseTabScript(shell, log.StartTime!.Value, exitCleanly: true));
            if (OperatingSystem.IsLinux()) close.Environment["BS_PROC_PS"] = "1";
            using (var p = Process.Start(close)!)
            {
                var error = p.StandardError.ReadToEndAsync();
                try { Assert.True(p.WaitForExit(20000)); }
                finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                Assert.True(p.ExitCode == 0, error.Result);
            }
            Assert.True(host.WaitForExit(15000), "the host ends with its tab");
            Assert.True(SpinWait.SpinUntil(() => tree.All(Gone), 10000), "left: " + string.Join(", ", tree.Where(p => !Gone(p))));
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { Exited: true }, 5000), Log(session, track));
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            host.WaitForExit(5000);
            foreach (var pid in tree)
            {
                try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    private static string Log(TabSession session, TabTrack track)
    {
        var file = Path.Combine(session.Directory, track.Id + ".log");
        return File.Exists(file) ? File.ReadAllText(file) : "(no log)";
    }

    private static void Executable(string path, string content)
    {
        File.WriteAllText(path, content);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The process and all its descendants now (pgrep -P, as bs_kids on macOS).</summary>
    private static void Collect(int pid, HashSet<int> into)
    {
        if (!into.Add(pid)) return;
        var (output, _) = Bash("pgrep -P " + pid + " || true");
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Collect(int.Parse(line, CultureInfo.InvariantCulture), into);
    }

    /// <summary>Gone: no such process, or a zombie (exited, its parent not yet waited).</summary>
    private static bool Gone(int pid)
    {
        var (state, _) = Bash("ps -o state= -p " + pid + " || true");
        return state.Trim() is "" || state.Trim().StartsWith('Z');
    }

    private static string Text(TabMirror mirror)
    {
        var text = new StringBuilder();
        MirrorPosition? from = null;
        while (mirror.Read(from) is { Data.Length: > 0 } chunk)
        {
            text.Append(Encoding.UTF8.GetString(chunk.Data));
            from = chunk.Next;
        }
        return text.ToString();
    }

    private static (string Output, int Code) Bash(string script, bool ps = false)
    {
        var psi = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        if (ps && OperatingSystem.IsLinux()) psi.Environment["BS_PROC_PS"] = "1";
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        try { Assert.True(p.WaitForExit(20000)); }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        return (output.Result, p.ExitCode);
    }
}
