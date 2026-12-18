using System.Text;
using BoosterAI;
using Xunit;

public class TabLogTests
{
    [Fact]
    public void ParsesAllEvents()
    {
        var log = TabLog.Parse("1793007089922 start pid=7926 starttime=41427\n1793007089928 cli-start\n" +
                               "1793007090936 cli-exit rc=3\n1793007161230 exit\n");
        Assert.Equal(new TabLog(7926, 41427, true, 3, true) { CliStartAt = 1793007089928, CliGeneration = 1 }, log);
    }

    [Fact]
    public void IgnoresBlankBrokenAndHalfWrittenLines()
    {
        var log = TabLog.Parse("\r\ngarbage line\n1793007089922 start pid=12 starttime=99\r\n1793007089928 cli-start\n17930070");
        Assert.Equal(new TabLog(12, 99, true, null, false) { CliStartAt = 1793007089928, CliGeneration = 1 }, log);
    }

    [Fact]
    public void MissingValuesStayNull() =>
        Assert.Equal(new TabLog(null, null, false, -1, false), TabLog.Parse("1 start pid=x\n2 cli-exit\n"));
}

public class TabStatusTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(3);
    private static readonly TabLog Running = new(10, 500, true, null, false);
    private static long? Alive(int pid) => 500;

    [Fact]
    public void NoLogIsStartingThenNotStarted()
    {
        Assert.Equal(TabState.Starting, TabStatus.Evaluate(null, Soon, Alive));
        Assert.Equal(TabState.NotStarted, TabStatus.Evaluate(null, TabStatus.StartTimeout, Alive));
    }

    [Fact]
    public void RunningWhileTheShellLives() => Assert.Equal(TabState.Running, TabStatus.Evaluate(Running, Soon, Alive));

    [Fact]
    public void CliExitCodes()
    {
        Assert.Equal(TabState.CliExited, TabStatus.Evaluate(Running with { CliExit = 3 }, Soon, Alive));
        Assert.Equal(TabState.CliExited, TabStatus.Evaluate(Running with { CliExit = 0 }, Soon, Alive));
        Assert.Equal(TabState.CliMissing, TabStatus.Evaluate(Running with { CliExit = 127 }, Soon, Alive));
        Assert.Equal(TabState.CliMissing, TabStatus.Evaluate(Running with { CliExit = 126 }, Soon, Alive));
    }

    [Fact]
    public void FailedCdBeforeTheCliIsNotStarted() =>
        Assert.Equal(TabState.NotStarted, TabStatus.Evaluate(Running with { CliStarted = false, CliExit = 1 }, Soon, Alive));

    [Fact]
    public void ExitLineMeansClosedEvenIfTheProcessIsGone()
    {
        Assert.Equal(TabState.Closed, TabStatus.Evaluate(Running with { Exited = true }, Soon, _ => null));
        Assert.Equal(TabState.Closed, TabStatus.Evaluate(Running with { CliExit = 3, Exited = true }, Soon, Alive));
    }

    [Fact]
    public void LostWhenThePidIsGoneOrReused()
    {
        Assert.Equal(TabState.Lost, TabStatus.Evaluate(Running, Soon, _ => null));
        Assert.Equal(TabState.Lost, TabStatus.Evaluate(Running, Soon, _ => 501));
        Assert.Equal(TabState.Lost, TabStatus.Evaluate(Running with { CliExit = 3 }, Soon, _ => null));
    }

    [Fact]
    public void WithoutLivenessOrStartTimeTrustTheLog()
    {
        Assert.Equal(TabState.Running, TabStatus.Evaluate(Running, Soon, null));
        Assert.Equal(TabState.Running, TabStatus.Evaluate(Running with { StartTime = null }, Soon, _ => 123));
    }

    [Fact]
    public void OnlyUnexpectedStatesNotify()
    {
        Assert.False(TabStatus.IsUnexpected(TabState.Running, null));
        Assert.False(TabStatus.IsUnexpected(TabState.CliExited, 0));
        Assert.True(TabStatus.IsUnexpected(TabState.CliExited, 1));
        foreach (var s in new[] { TabState.Closed, TabState.Lost, TabState.NotStarted, TabState.CliMissing })
            Assert.True(TabStatus.IsUnexpected(s, null));
    }

    [Fact]
    public void ProcStatStartTimeSurvivesSpacesInTheName()
    {
        const string rest = " S 1 2 2 0 -1 4194560 100 0 0 0 1 2 0 0 20 0 1 0 41427 9000 100";
        Assert.Equal(41427, TabStatus.ParseProcStartTime("7926 (bash)" + rest));
        Assert.Equal(41427, TabStatus.ParseProcStartTime("7926 (my ) cli)" + rest));
        Assert.Null(TabStatus.ParseProcStartTime("garbage"));
    }

    [Fact]
    public void SessionWritesAnLfLibAndNumbersTheTabs()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new TabSession(root, new DateTime(2026, 10, 26, 12, 0, 0));
            Assert.Equal("BoosterAI-20261026-120000", s.WindowName);
            Assert.DoesNotContain('\r', File.ReadAllText(Path.Combine(s.Directory, "tab-lib.sh")));
            var a = s.NewTrack()!;
            Assert.Equal("tab1", a.Id);
            Assert.Equal("tab2", s.NewTrack()!.Id);
            Assert.EndsWith("/tab-lib.sh", a.Lib);
            File.WriteAllText(Path.Combine(s.Directory, "tab1.log"), "1 start pid=5 starttime=6\n");
            Assert.Equal(5, s.ReadLog("tab1")!.Pid);
            Assert.Null(s.ReadLog("tab2"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void OutputActivityBecomesIdleAfterOneQuietMinuteAndHooksWin()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-activity-" + Guid.NewGuid().ToString("N"));
        var now = DateTime.UtcNow;
        try
        {
            var session = new TabSession(root, now);
            var track = session.NewTrack()!;
            var log = new TabLog(5, 6, true, null, false);
            var timing = Path.Combine(session.Directory, track.Id + ".timing");
            Assert.Equal(Activity.Unknown, session.ReadActivity(track.Id, log, now));
            File.WriteAllText(timing, "0.1 7\n");
            File.SetLastWriteTimeUtc(timing, now.AddSeconds(-2));
            Assert.Equal(Activity.Busy, session.ReadActivity(track.Id, log, now));

            File.SetLastWriteTimeUtc(timing, now.AddSeconds(-TabStatus.OutputIdleTimeout.TotalSeconds - 1));
            Assert.Equal(Activity.Idle, session.ReadActivity(track.Id, log, now));
            Assert.Equal(Activity.Busy, session.ReadActivity(track.Id, log with { Activity = Activity.Busy }, now));
        }
        finally { TestShell.StopLeftovers(root); if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [LinuxFact]
    public void TrackedInteractiveCommandShowsOutputAndWritesOnlyTiming()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Path.Combine(Path.GetTempPath(), "bs-pty-" + Guid.NewGuid().ToString("N"));
        try
        {
            var session = new TabSession(root, DateTime.UtcNow);
            File.WriteAllText(Path.Combine(session.Directory, "tab-lib.sh"), TabSession.Lib);
            var psi = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true, WorkingDirectory = session.Directory };
            TestShell.Configure(psi, root);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("shopt -s expand_aliases && alias printf='printf alias:%s' && . ./tab-lib.sh . tab1 && bs_cli && bs_run 'printf sample-output'");
            using var process = System.Diagnostics.Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            Assert.Equal(0, process.ExitCode);
            Assert.Contains("alias:sample-output", output);
            var timing = File.ReadAllText(Path.Combine(session.Directory, "tab1.timing"));
            Assert.DoesNotContain("sample-output", timing);
            Assert.Equal(Activity.Busy, session.ReadActivity("tab1", session.ReadLog("tab1"), DateTime.UtcNow));
        }
        finally { TestShell.StopLeftovers(root); if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [LinuxFact]
    public void TrackedInteractiveCommandLeavesNoTypescriptFileInTheWorkingDirectory()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Path.Combine(Path.GetTempPath(), "bs-pty-" + Guid.NewGuid().ToString("N"));
        try
        {
            var session = new TabSession(root, DateTime.UtcNow);
            File.WriteAllText(Path.Combine(session.Directory, "tab-lib.sh"), TabSession.Lib);
            var work = Path.Combine(root, "project");
            Directory.CreateDirectory(work);
            var psi = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true, WorkingDirectory = work };
            TestShell.Configure(psi, root);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(". \"$1/tab-lib.sh\" \"$1\" tab1 && bs_cli && bs_run 'printf sample-output'");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add(session.Directory);
            using var process = System.Diagnostics.Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            Assert.Equal(0, process.ExitCode);
            Assert.Contains("sample-output", output);
            Assert.True(File.Exists(Path.Combine(session.Directory, "tab1.timing")));
            Assert.Empty(Directory.GetFileSystemEntries(work));
        }
        finally { TestShell.StopLeftovers(root); if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}

public class TrackedScriptTests
{
    private static readonly TabTrack Track = new("/mnt/c/Users/o'l w/s/tab-lib.sh", "/mnt/c/Users/o'l w/s", "tab1");

    [Fact]
    public void LogsAroundTheCliAndKeepsTheShellAsAChild()
    {
        var script = Launcher.TabScript(new TabConfig { Directory = "~/proj", Llm = "claude", Model = "claude-opus-5-5", Orkester = true }, null, Track);
        Assert.Contains("(bs_cli 2>/dev/null || true) && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto bs_run ", script);
        Assert.Contains("claude --model", script);
        Assert.Contains("/orkester", script);
        Assert.Contains("(bs_done 0 2>/dev/null || true) || (bs_done $? 2>/dev/null || true)", script);
        Assert.Contains("&& bs_shell || bash", script);
    }

    [Fact]
    public void ShellOnlyTabIsTrackedToo()
    {
        var script = Launcher.TabScript(new TabConfig { Llm = Catalog.ShellOnly }, null, Track);
        Assert.Contains("\nthen cd ~ || true && (bs_reset 2>/dev/null || true) && (bs_logo 2>/dev/null || true) && (bs_cli 2>/dev/null || true) && bs_run 'bash'", script);
    }

    [Fact]
    public void TrackedScriptsNeverContainSemicolons()
    {
        foreach (var llm in Catalog.Llms)
        {
            Assert.DoesNotContain(';', Launcher.TabScript(new TabConfig { Llm = llm, Orkester = true, Model = "x" }, null, Track));
            Assert.DoesNotContain(';', Launcher.TabScript(new TabConfig { Llm = llm }, "hej", Track));
        }
    }

    [Fact]
    public void RestartsJoinTheSessionWindow()
    {
        var args = Launcher.WindowsTerminalArgs([new TabConfig { Name = "A" }, new TabConfig { Name = "B" }], "Ubuntu", null,
            [Track, Track with { Id = "tab2" }], "BoosterAI-x");
        Assert.Equal(["-w", "BoosterAI-x"], args.Take(2));
        Assert.Contains(args, a => a.Contains("'tab2'"));
    }
}

public class NotifierTests
{
    [Fact]
    public void ToastEscapesXmlAndPowerShellQuotes()
    {
        var script = Notifier.ToastScript("BoosterAI", "Rock 'n' <roll> & co");
        Assert.Contains("Rock &apos;n&apos; &lt;roll&gt; &amp; co", script);
        Assert.Contains($"CreateToastNotifier('{Notifier.AppId}')", script);
    }

    [Fact]
    public void ToastRunsHiddenWithTheScriptEncoded()
    {
        var args = Notifier.ToastArgs("T", "B");
        Assert.Equal(["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand"], args[..5]);
        Assert.Equal(Notifier.ToastScript("T", "B"), Encoding.Unicode.GetString(Convert.FromBase64String(args[5])));
    }

    [Fact]
    public void ToastClickLaunchesTheShowProtocol()
    {
        var script = Notifier.ToastScript("T", "B");
        Assert.Contains("<toast activationType=\"protocol\" launch=\"boosterai:show\">", script);
    }

    [Fact]
    public void QuestionToastsCanBeDismissedByTheirOwnTag()
    {
        var script = Notifier.ToastScript("T", "B", openQuestion: true, "one");
        Assert.Contains("$toast.Tag = 'one'", script);
        Assert.Contains("$toast.Group = 'Questions'", script);
        Assert.Contains($"History.Remove('one', 'Questions', '{Notifier.AppId}')", Notifier.DismissToastScript("one"));
        Assert.DoesNotContain("$toast.Tag", Notifier.ToastScript("T", "B"));

        var linux = Notifier.CloseLinuxNotificationArgs(42);
        Assert.Equal("org.freedesktop.Notifications.CloseNotification", linux[^2]);
        Assert.Equal("42", linux[^1]);
    }

    [Fact]
    public void ProtocolCommandStartsThisCopyWithTheUri()
    {
        Assert.Equal("\"C:\\Apps\\BoosterAI.exe\" \"%1\"", Notifier.LaunchCommand(@"C:\Apps\BoosterAI.exe"));
        Assert.Equal("\"C:\\dotnet\\dotnet.exe\" \"C:\\src\\BoosterAI.dll\" \"%1\"",
            Notifier.LaunchCommand(@"C:\dotnet\dotnet.exe", @"C:\src\BoosterAI.dll"));
        Assert.Null(Notifier.LaunchCommand(""));
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\BoosterAI\BoosterAI.exe", null, true)]
    [InlineData("/home/me/src/booster-ai/src/BoosterAI/bin/Release/net10.0/BoosterAI", null, true)]
    [InlineData(@"C:\dotnet\dotnet.exe", @"C:\src\BoosterAI.dll", true)]
    [InlineData("/usr/bin/dotnet", "/src/BoosterAI.dll", true)]
    [InlineData(@"C:\src\tests\BoosterAI.Tests\bin\Debug\net10.0\testhost.exe", null, false)]
    [InlineData("/src/tests/BoosterAI.Tests/bin/Debug/net10.0/testhost", null, false)]
    [InlineData(@"C:\dotnet\dotnet.exe", @"C:\src\testhost.dll", false)]
    [InlineData(@"C:\dotnet\dotnet.exe", null, false)]
    [InlineData(@"C:\Users\me\Downloads\BoosterAI-Setup-0.55.0-win-x64.exe", null, false)]
    [InlineData(@"C:\Tools\powershell.exe", null, false)]
    [InlineData(null, null, false)]
    public void OnlyBoosterAiItselfCountsAsTheApp(string? processPath, string? entryAssembly, bool app) =>
        Assert.Equal(app, Notifier.IsAppProcess(processPath, entryAssembly));

    [Fact]
    public void TesthostAndToolsNeverRegisterTheProtocol()
    {
        const string installed = @"C:\Users\me\AppData\Local\Programs\BoosterAI\BoosterAI.exe";
        Assert.Null(Notifier.RegistrationCommand(@"C:\src\bin\testhost.exe", null, installed, _ => true));
        Assert.Null(Notifier.RegistrationCommand(@"C:\dotnet\dotnet.exe", @"C:\src\testhost.dll", installed, _ => true));
        Assert.Null(Notifier.RegistrationCommand(@"C:\Downloads\BoosterAI-Setup-1.0.0-win-x64.exe", null, installed, _ => true));
    }

    [Fact]
    public void TheInstalledCopyIsRegisteredWhenItExistsElseThisCopy()
    {
        const string installed = @"C:\Users\me\AppData\Local\Programs\BoosterAI\BoosterAI.exe";
        const string dev = @"C:\src\booster-ai\src\BoosterAI\bin\Release\net10.0\BoosterAI.exe";
        Assert.Equal($"\"{installed}\" \"%1\"", Notifier.RegistrationCommand(dev, null, installed, p => p == installed));
        Assert.Equal($"\"{installed}\" \"%1\"", Notifier.RegistrationCommand(installed, null, installed, p => p == installed));
        Assert.Equal($"\"{dev}\" \"%1\"", Notifier.RegistrationCommand(dev, null, installed, _ => false));
        Assert.Equal($"\"{dev}\" \"%1\"", Notifier.RegistrationCommand(dev, null, null, _ => true));
        Assert.Equal("\"C:\\dotnet\\dotnet.exe\" \"C:\\src\\BoosterAI.dll\" \"%1\"",
            Notifier.RegistrationCommand(@"C:\dotnet\dotnet.exe", @"C:\src\BoosterAI.dll", installed, _ => false));
    }

    [Theory]
    [InlineData(new[] { "boosterai:question" }, true)]
    [InlineData(new[] { "boosterai:question/" }, true)]
    [InlineData(new[] { "BOOSTERAI:Question" }, true)]
    [InlineData(new[] { "boosterai:show" }, false)]
    [InlineData(new string[0], false)]
    public void TheQuestionClickIsRecognisedInTheStartArguments(string[] args, bool question) =>
        Assert.Equal(question, Notifier.IsQuestionLaunch(args));

    [Fact]
    public void TheTestRunSendsNotificationsToTheFakeAndLeavesTheRegistrationAlone()
    {
        // #269: a Windows test run once pointed HKCU\Software\Classes\boosterai at testhost.exe.
        var before = RegistrySnapshot();
        var title = "T-" + Guid.NewGuid().ToString("N");
        Notifier.Show(title, "B", openQuestion: true);
        Assert.True(Notifier.WaitIdle());
        Assert.Contains(TestTerminal.Notifications, n => n.Title == title && n.OpenQuestion);
        // Even the real path refuses in this process: testhost is not BoosterAI, so nothing is shown or registered.
        Assert.False(Notifier.IsAppProcess(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location));
        Assert.False(Notifier.ShowOnSystem(title, "B", openQuestion: false));
        Assert.False(Notifier.Register());
        Assert.Equal(before, RegistrySnapshot());
    }

    [Fact]
    public void AViewModelErrorNotificationReachesTheFake()
    {
        // ViewModels' failed-start toast (#269 reached Notifier.Show this way) goes to the test fake.
        var name = TestTerminal.FailPrefix + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig { Notifications = true, SoundEffects = false, Tabs = [new() { Name = name, Directory = "~/alpha" }] });
        Assert.False(vm.Launch());
        Assert.True(Notifier.WaitIdle());
        Assert.Contains(TestTerminal.Notifications, n => n.Body.Contains("synthetic terminal failure"));
    }

    [Fact]
    public void TheDefaultQuotaAndChannelNotificationsReachTheFake()
    {
        // A Windows run showed real quota toasts from test data; the view model's own defaults are Notifier.Show.
        var vm = new MainViewModel(new AppConfig { Notifications = true });
        var quota = "Q-" + Guid.NewGuid().ToString("N");
        var channel = "C-" + Guid.NewGuid().ToString("N");
        vm.QuotaNotify("BoosterAI", quota);
        vm.ShowNotification("BoosterAI", channel, true);
        Assert.True(Notifier.WaitIdle());
        Assert.Contains(TestTerminal.Notifications, n => n.Body == quota && !n.OpenQuestion);
        Assert.Contains(TestTerminal.Notifications, n => n.Body == channel && n.OpenQuestion);
    }

    /// <summary>The protocol and AppUserModelID registrations as text; empty off Windows, where there is no registry.</summary>
    private static string RegistrySnapshot()
    {
        if (!OperatingSystem.IsWindows()) return "";
        var text = new StringBuilder();
        foreach (var path in new[] { @"Software\Classes\" + Notifier.Protocol, @"Software\Classes\" + Notifier.Protocol + @"\shell\open\command",
                     @"Software\Classes\AppUserModelId\" + Notifier.AppId })
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
            text.Append(path).Append(key is null ? " (none)" : "").Append('\n');
            if (key is null) continue;
            foreach (var name in key.GetValueNames().Order()) text.Append(name).Append('=').Append(key.GetValue(name)).Append('\n');
        }
        return text.ToString();
    }

    [Fact]
    public void LinuxNotificationWaitsForItsDefaultAction()
    {
        var args = Notifier.LinuxClickableArgs("T", "B");
        Assert.Contains("--wait", args);
        Assert.Contains(args, a => a.StartsWith("--action=default="));
        Assert.Equal(["T", "B"], args[^2..]);
    }
}

public class DeniedCommandTests
{
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void ParsesDeniedCommandLines()
    {
        var log = TabLog.Parse($"1 start pid=5 starttime=9\n2 cli-start\n3 denied cli=agy cmd={B64("git status && gh auth status")}\n4 cli-exit rc=0\n");
        Assert.Equal(["git status && gh auth status"], log.Denied!);
        Assert.Equal(TabState.Denied, TabStatus.Evaluate(log, TimeSpan.Zero, null));
        Assert.True(TabStatus.IsUnexpected(TabState.Denied, 0));
    }

    [Fact]
    public void BrokenOrEmptyCommandStillCountsAsDenied() =>
        Assert.Equal(["", ""], TabLog.Parse("1 denied cli=agy cmd=\n2 denied cli=agy cmd=%%%\n").Denied!);

    [Fact]
    public void NoDenialKeepsTheNormalExit() =>
        Assert.Equal(TabState.CliExited, TabStatus.Evaluate(TabLog.Parse("1 start pid=5\n2 cli-start\n3 cli-exit rc=0\n"), TimeSpan.Zero, null));

    /// <summary>The real tab-lib.sh formatter on an agy stream-json run that stopped at a denied command (recorded 2026-10-26).</summary>
    [LinuxFact]
    public void FormatterLogsTheDeniedAgyCommand()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3")) return;
        var dir = Directory.CreateTempSubdirectory("bs-denied").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "tab-lib.sh"), TabSession.Lib);
            File.WriteAllText(Path.Combine(dir, "stream.jsonl"), """
                {"event":"init","conversation_id":"c","init":{"model":"m"}}
                {"event":"step_update","step_update":{"step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"git status && gh auth status"}}}}
                {"event":"result","result":{"status":"SUCCESS","response":"","num_turns":1,"denied_actions":[{"action":"command","display_name":"RunCommand"}]}}
                """);
            var psi = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true, WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(". ./tab-lib.sh . t && bs_stream cat stream.jsonl");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Contains("denied without asking: git status && gh auth status", output);
            Assert.Equal(["git status && gh auth status"], TabLog.Parse(File.ReadAllText(Path.Combine(dir, "t.log"))).Denied!);
        }
        finally { TestShell.StopLeftovers(dir); Directory.Delete(dir, recursive: true); }
    }

    private const string TwoTurns = """
        {"type":"assistant","message":{"content":[{"type":"text","text":"first"}]}}
        {"type":"result","is_error":false,"num_turns":11,"duration_ms":62000}
        {"type":"assistant","message":{"content":[{"type":"text","text":"second"}]}}
        {"type":"result","is_error":false,"num_turns":3,"duration_ms":9000}
        """;

    private static string RunStream(string stream, string? path = null) => RunStreamWithLog(stream, path).Output;

    /// <summary>The formatter's output and the tab log it wrote (turn-done / turn-start events).</summary>
    private static (string Output, string Log) RunStreamWithLog(string stream, string? path = null)
    {
        var dir = Directory.CreateTempSubdirectory("bs-turns").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "tab-lib.sh"), TabSession.Lib);
            File.WriteAllText(Path.Combine(dir, "stream.jsonl"), stream + "\n");
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            if (path != null) psi.Environment["PATH"] = path;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(". ./tab-lib.sh . t && bs_stream sh -c 'cat stream.jsonl; exit 3'; echo \"rc=$?\"");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            var log = Path.Combine(dir, "t.log");
            return (output, File.Exists(log) ? File.ReadAllText(log) : "");
        }
        finally { TestShell.StopLeftovers(dir); Directory.Delete(dir, recursive: true); }
    }

    private static string[] TurnEvents(string log) => log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split(' ')[1]).Where(e => e.StartsWith("turn-", StringComparison.Ordinal)).ToArray();

    /// <summary>Each turn end is logged for BoosterAI (Watching), and the next output logs that the CLI works again.</summary>
    [LinuxFact]
    public void FormatterLogsTurnEndsAndResumedOutput()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3")) return;
        var (_, log) = RunStreamWithLog(TwoTurns);
        Assert.Equal(["turn-done", "turn-start", "turn-done"], TurnEvents(log));
        var parsed = TabLog.Parse(log);
        Assert.NotNull(parsed.WatchingSince);
    }

    [LinuxFact]
    public void FormatterLogsAgyTurnEndsToo()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3")) return;
        var (_, log) = RunStreamWithLog("""
            {"event":"result","result":{"status":"SUCCESS","num_turns":2}}
            {"event":"step_update","step_update":{"text_delta":"again"}}
            """);
        Assert.Equal(["turn-done", "turn-start"], TurnEvents(log));
        Assert.Null(TabLog.Parse(log).WatchingSince);
    }

    /// <summary>Every result event ends a turn, not the run: only the CLI's exit prints the final line, with its own code.</summary>
    [LinuxFact]
    public void FormatterSeparatesTurnEndsFromTheRunExit()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3")) return;
        var lines = RunStream(TwoTurns).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["first", "== turn done: 11 turns, 62 s", "second", "== turn done: 3 turns, 9 s"], lines[..4]);
        Assert.Matches(@"^== exit 3, total \d+ s$", lines[4]);
        Assert.Equal("rc=3", lines[5]);
    }

    [LinuxFact]
    public void FallbackFormatterFollowsTheSamePrinciple()
    {
        if (!OperatingSystem.IsLinux()) return;
        var bin = Directory.CreateTempSubdirectory("bs-nopy").FullName;
        try
        {
            foreach (var tool in new[] { "sh", "cat", "grep", "sed", "touch", "seq" })
                File.CreateSymbolicLink(Path.Combine(bin, tool), "/usr/bin/" + tool);
            var (output, log) = RunStreamWithLog(TwoTurns, bin);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["first", "== turn done", "second", "== turn done"], lines[..4]);
            Assert.Equal(["turn-done", "turn-start", "turn-done"], TurnEvents(log));
            Assert.Matches(@"^== exit 3, total \d+ s$", lines[4]);
            Assert.Equal("rc=3", lines[5]);
        }
        finally { Directory.Delete(bin, recursive: true); }
    }

    /// <summary>bs_stream applies the user's alias for the CLI (agy='agy --dangerously-skip-permissions'), which bash itself skips for an argument.</summary>
    [LinuxFact]
    public void StreamAppliesTheCliAlias()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-alias").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "tab-lib.sh"), TabSession.Lib);
            var psi = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true, WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("shopt -s expand_aliases && alias printf='printf %s,%s,%s --skip' && . ./tab-lib.sh . t && bs_stream printf 'two words' x");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.StartsWith("--skip,two words,x", output.Trim());
        }
        finally { TestShell.StopLeftovers(dir); Directory.Delete(dir, recursive: true); }
    }
}

public class InPlaceRestartTests
{
    private static readonly TabTrack Track = new("/s/tab-lib.sh", "/s", "tab1");
    private static TabConfig Tab(string llm, string model = "x", bool orkester = true) =>
        new() { Directory = "~/proj", Llm = llm, Model = model, Orkester = orkester };

    [Fact]
    public void ModelChangeOnClaudeContinuesTheConversation()
    {
        var script = Launcher.RestartScript(Tab("claude", "y"), Track, resume: true);
        Assert.Contains("\nCLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto bs_run 'claude --continue --model", script);
        Assert.Contains("--settings", script);
        Assert.Contains("(bs_done 0 2>/dev/null || true) || (bs_done $? 2>/dev/null || true)", script);
    }

    [Fact]
    public void ModelChangeOnCodexResumesTheLastSession() => Assert.Contains(
        "\nbs_run 'codex resume --last -c tui.auto_recap=false --model", Launcher.RestartScript(Tab("codex", "y"), Track, resume: true));

    [Fact]
    public void LlmChangeStartsFreshWithTheOrchestra() => Assert.Contains(
        "&& bs_run 'agy --model", Launcher.RestartScript(Tab("agy"), Track, resume: false));

    [Fact]
    public void RestartScriptsHaveNoSemicolonsAndNoTrailingShell()
    {
        foreach (var llm in Catalog.Llms)
            foreach (var resume in new[] { false, true })
            {
                var script = Launcher.RestartScript(Tab(llm), Track, resume);
                Assert.DoesNotContain(';', script);
                Assert.False(script.EndsWith("bash"), script);
            }
    }

    [Theory]
    [InlineData("claude", "claude", false, true)]
    [InlineData("codex", "codex", false, true)]
    [InlineData("agy", "agy", false, false)]
    [InlineData("claude", "codex", false, false)]
    [InlineData("claude", "claude", true, false)]   // a one-shot run starts fresh
    public void ResumesOnlyAModelChangeOnClaudeOrCodex(string from, string to, bool once, bool resumes)
    {
        var target = Tab(to);
        target.NonInteractive = once;
        Assert.Equal(resumes, Launcher.CanResume(Tab(from), target));
    }

    [Fact]
    public void TurnEventsTrackWatchingUntilOutputOrANewCli()
    {
        Assert.Null(TabLog.Parse("1 start pid=5\n2 cli-start\n").WatchingSince);
        Assert.Equal(300, TabLog.Parse("1 start pid=5\n2 cli-start\n300 turn-done\n").WatchingSince);
        Assert.Equal(500, TabLog.Parse("1 start pid=5\n2 cli-start\n300 turn-done\n400 turn-start\n500 turn-done\n").WatchingSince);
        Assert.Null(TabLog.Parse("1 start pid=5\n2 cli-start\n300 turn-done\n400 turn-start\n").WatchingSince);
        Assert.Null(TabLog.Parse("1 start pid=5\n2 cli-start\n300 turn-done\n400 cli-exit rc=0\n500 cli-start\n").WatchingSince);
        // Watching is still a running tab: the CLI lives.
        Assert.Equal(TabState.Running, TabStatus.Evaluate(TabLog.Parse("1 start pid=5\n2 cli-start\n3 turn-done\n"), TimeSpan.Zero, null));
    }

    [Fact]
    public void ReadActivityShowsWatchingUntilOutputResumesOrTheCliExits()
    {
        var dir = Directory.CreateTempSubdirectory("bs-watch").FullName;
        try
        {
            var session = TabSession.Open(dir);
            var now = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(dir, "tab1.timing"), "");
            File.SetLastWriteTimeUtc(Path.Combine(dir, "tab1.timing"), now.AddMinutes(-20));
            var watching = TabLog.Parse("1 start pid=5\n2 cli-start\n3 turn-done\n");
            Assert.Equal(Activity.Watching, session.ReadActivity("tab1", watching, now));
            // Output again: back to the output timing (busy while it writes).
            File.SetLastWriteTimeUtc(Path.Combine(dir, "tab1.timing"), now);
            Assert.Equal(Activity.Busy, session.ReadActivity("tab1", TabLog.Parse("1 start pid=5\n2 cli-start\n3 turn-done\n4 turn-start\n"), now));
            // The CLI exited: no longer watching (the state becomes CliExited).
            var exited = TabLog.Parse("1 start pid=5\n2 cli-start\n3 turn-done\n4 cli-exit rc=0\n");
            Assert.NotEqual(Activity.Watching, session.ReadActivity("tab1", exited, now));
            Assert.Equal(TabState.CliExited, TabStatus.Evaluate(exited, TimeSpan.Zero, null));
        }
        finally { TestShell.StopLeftovers(dir); Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void WatchingMinutesCountFromTheTurnEnd()
    {
        var now = new DateTime(2026, 10, 28, 10, 0, 0, DateTimeKind.Utc);
        var ms = new DateTimeOffset(now.AddMinutes(-12).AddSeconds(-30)).ToUnixTimeMilliseconds();
        Assert.Equal(12, TabStatus.WatchingMinutes(ms, now));
        Assert.Equal(0, TabStatus.WatchingMinutes(null, now));
        Assert.Equal(0, TabStatus.WatchingMinutes(new DateTimeOffset(now.AddMinutes(1)).ToUnixTimeMilliseconds(), now));
    }

    [Fact]
    public void WatchingShowsHoursAndItsTooltipTheDay()
    {
        // #208: above 59 minutes the status reads "1 h 15 min"; the tooltip names the day of an earlier turn end.
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig()] });
        var tab = vm.Tabs[0];
        var since = DateTimeOffset.UtcNow.AddMinutes(-75).AddSeconds(-10);
        tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: since.ToUnixTimeMilliseconds());
        Assert.Equal(Loc.Format("tabstate.watching", HumanTime.Minutes(75)), tab.StatusText);
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: old.ToUnixTimeMilliseconds());
        Assert.Equal(Loc.Format("tabstate.watching.tip", HumanTime.Day(old, DateTimeOffset.UtcNow)), tab.StatusTip);
        Assert.NotEqual(HumanTime.Clock(old), HumanTime.Day(old, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void OneShotTabGoesRunningWatchingRunningIdle()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig()] });
        var tab = vm.Tabs[0];
        var launched = tab.ToConfig(forLaunch: true);
        launched.NonInteractive = true;
        launched.Orkester = true;
        tab.LaunchedAs = launched;

        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.Equal(Loc.Get("tabstate.busy"), tab.StatusText);
        var running = tab.StatusBrushKey;

        var since = DateTimeOffset.UtcNow.AddMinutes(-12).ToUnixTimeMilliseconds();
        tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: since);
        Assert.Equal(Activity.Watching, tab.Activity);
        Assert.Equal(Loc.Format("tabstate.watching", HumanTime.Minutes(12)), tab.StatusText);
        Assert.NotEqual(Loc.Get("tabstate.idle"), tab.StatusText);
        Assert.NotEqual(running, tab.StatusBrushKey);
        Assert.NotEqual(tab.StatusText, tab.StatusTip);
        Assert.False(tab.CanRestart);
        // A repeated poll changes nothing (no notification) but keeps the minutes current.
        Assert.False(tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: since));

        // Output again (timing idle after a quiet minute still counts as busy for a one-shot run).
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(Loc.Get("tabstate.busy"), tab.StatusText);

        tab.SetState(TabState.Running, null, activity: Activity.Watching, watchingSince: since);
        tab.SetState(TabState.CliExited, 0);
        Assert.Equal(Loc.Get("tabstate.idle"), tab.StatusText);
        Assert.True(tab.CanRestart);
    }

    [Theory]
    [InlineData("claude", true)]
    [InlineData("codex", true)]
    [InlineData("agy", true)]
    [InlineData(Catalog.ShellOnly, false)]
    public void ExplicitContinueIsOfferedOnlyAfterAnInteractiveTabEnds(string llm, bool supported)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = llm }] });
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        Assert.False(tab.CanContinueClosed);
        var raised = new List<string?>();
        tab.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.False(tab.CanContinueClosed);
        tab.SetState(TabState.CliExited, 0);
        Assert.Equal(supported, tab.CanContinueClosed);
        Assert.Contains(nameof(TabViewModel.CanContinueClosed), raised);
        tab.SetState(TabState.Closed, null);
        Assert.Equal(supported, tab.CanContinueClosed);
        tab.SetState(TabState.Starting, null);
        Assert.False(tab.CanContinueClosed);
        tab.LaunchedAs.NonInteractive = true;
        tab.LaunchedAs.Orkester = true;
        tab.SetState(TabState.CliExited, 0);
        Assert.False(tab.CanContinueClosed);
    }

    [Fact]
    public void ActivityFollowsTheHooksAndANewCliStartsOver()
    {
        Assert.Equal(Activity.Unknown, TabLog.Parse("1 start pid=5\n2 cli-start\n").Activity);
        Assert.Equal(Activity.Busy, TabLog.Parse("1 start pid=5\n2 cli-start\n3 busy\n").Activity);
        Assert.Equal(Activity.Idle, TabLog.Parse("1 start pid=5\n2 cli-start\n3 busy\n4 idle\n").Activity);
        var restarted = TabLog.Parse("1 start pid=5\n2 cli-start\n3 idle\n4 cli-exit rc=143\n5 cli-start\n");
        Assert.Equal(Activity.Unknown, restarted.Activity);
        Assert.Null(restarted.CliExit);
        Assert.Equal(TabState.Running, TabStatus.Evaluate(restarted, TimeSpan.Zero, null));
    }

    [Fact]
    public void StopsOnlyAForegroundGroupThatIsNotTheShell()
    {
        var script = Launcher.StopForegroundScript(42);
        // The group is read through bs_pstat (#635): /proc on Linux, ps on macOS.
        Assert.StartsWith(Launcher.ProcShell, script);
        Assert.Contains("$(bs_pstat 42 | cut -d' ' -f8)", script);
        Assert.Contains("[ \"$g\" != 42 ]", script);
        Assert.EndsWith("kill -TERM -- -$g", script);
    }

    private static TabViewModel Running(string llm, string model)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = llm, Model = model }] });
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null);
        return tab;
    }

    [Fact]
    public void ChangingLlmOrModelOfARunningTabOffersARestart()
    {
        var tab = Running("claude", "claude-opus-5-5");
        Assert.False(tab.IsChanged);
        Assert.False(tab.CanRestart);
        tab.Model = "claude-sonnet-5-5";
        Assert.True(tab.IsChanged);
        Assert.True(tab.CanRestart);
        Assert.True(tab.RestartResumes);
        tab.Llm = "codex";
        Assert.False(tab.RestartResumes);
        tab.Llm = "claude";
        tab.Model = "claude-opus-5-5";
        Assert.False(tab.IsChanged);
    }

    private static MainViewModel Rows(params TabState[] states)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = states.Select(_ => new TabConfig { Llm = "claude", Model = "claude-opus-5-5" }).ToList() });
        for (var i = 0; i < states.Length; i++)
        {
            vm.Tabs[i].LaunchedAs = vm.Tabs[i].ToConfig(forLaunch: true);
            vm.Tabs[i].SetState(states[i], states[i] == TabState.CliExited ? 0 : null, activity: states[i] == TabState.Running ? Activity.Busy : Activity.Unknown);
        }
        return vm;
    }

    [Fact]
    public void RestartAllIsOfferedFromTwoRestartableTabs()
    {
        var vm = Rows(TabState.Running, TabState.Running, TabState.CliExited);
        Assert.Equal(1, vm.RestartableCount);
        Assert.False(vm.CanRestartAll);
        vm.Tabs[1].SetState(TabState.CliExited, 0);
        Assert.Equal(2, vm.RestartableCount);
        Assert.True(vm.CanRestartAll);
        Assert.Equal(Loc.Format("restartAll.label", 2), vm.RestartAllLabel);
        vm.Tabs[0].Model = "claude-sonnet-5-5";
        Assert.Equal(3, vm.RestartableCount);
        Assert.False(Rows().CanRestartAll);
    }

    [Fact]
    public void RestartAllSeparatesBusyChangedTabsFromThoseThatRestartAtOnce()
    {
        var vm = Rows(TabState.Running, TabState.Running, TabState.Running, TabState.CliExited, TabState.Running);
        vm.Tabs[0].Model = "claude-sonnet-5-5";                        // changed, busy: asked about
        vm.Tabs[1].Model = "claude-sonnet-5-5";                        // changed, idle: at once
        vm.Tabs[1].SetState(TabState.Running, null, activity: Activity.Idle);
        vm.Tabs[2].Model = "claude-sonnet-5-5";                        // changed, busy, already waiting: left queued
        vm.Tabs[2].PendingRestart = true;
        // Tab 4 is unchanged and running: not restartable.
        var (now, busy) = vm.PlanRestartAll();
        Assert.Equal([vm.Tabs[1], vm.Tabs[3]], now);
        Assert.Equal([vm.Tabs[0]], busy);
    }

    [Fact]
    public void RestartAllOpensClosedTabsTogetherInOneWindow()
    {
        var names = new[] { "closed-a-" + Guid.NewGuid().ToString("N"), "closed-b-" + Guid.NewGuid().ToString("N") };
        var vm = new MainViewModel(new AppConfig
        {
            LinuxTerminal = "ptyxis",
            Tabs = names.Select(n => new TabConfig { Name = n, Llm = "claude", Model = "claude-opus-5-5" }).ToList(),
        });
        foreach (var row in vm.Tabs)
        {
            row.LaunchedAs = row.ToConfig(forLaunch: true);
            row.SetState(TabState.CliExited, 0);
        }
        var plan = vm.PlanRestartAll();
        Assert.Equal(2, plan.Now.Count);
        vm.RestartAll(plan, RestartChoice.Now);
        // One terminal start with both tabs (one window), not one start (and window) per tab.
        var start = Assert.Single(TestTerminal.For(names[0]));
        Assert.Equal(names, start.Tabs.Select(t => t.Name));
        Assert.DoesNotContain(TestTerminal.For(names[1]), r => r != start);
    }

    [Fact]
    public void RestartAllRestartsOrCancelsTheBusyTabs()
    {
        var vm = Rows(TabState.Running, TabState.CliExited, TabState.CliExited);
        vm.Tabs[0].Model = "claude-sonnet-5-5";
        var plan = vm.PlanRestartAll();
        vm.RestartAll(plan, RestartChoice.Cancel);
        Assert.False(vm.Tabs[0].PendingRestart);
        vm.RestartAll(plan, RestartChoice.Now);
        Assert.False(vm.Tabs[0].PendingRestart);
    }

    [Fact]
    public void WaitingForIdleEndsWhenTheChoiceIsUndoneOrTheTabStops()
    {
        var tab = Running("claude", "claude-opus-5-5");
        tab.Model = "claude-sonnet-5-5";
        tab.PendingRestart = true;
        tab.Model = "claude-opus-5-5";
        Assert.False(tab.PendingRestart);
        tab.Model = "claude-sonnet-5-5";
        tab.PendingRestart = true;
        tab.SetState(TabState.Closed, null);
        Assert.False(tab.PendingRestart);
    }

    /// <summary>The real tab-lib.sh: bs_next runs every queued restart and removes it; the hook command logs busy.</summary>
    [LinuxFact]
    public void LibRunsQueuedRestartsAndHooksLogActivity()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-next").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "tab-lib.sh"), TabSession.Lib);
            File.WriteAllText(Path.Combine(dir, "t.next"), "echo first >> out && printf 'echo second >> out\\n' > t.next\n");
            var hook = System.Text.Json.JsonDocument.Parse(TabSession.HooksJson(Path.Combine(dir, "t.log")))
                .RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
            var psi = new System.Diagnostics.ProcessStartInfo("bash") { WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(". ./tab-lib.sh . t && bs_next && sh -c \"$0\"");
            psi.ArgumentList.Add(hook);
            using (var p = System.Diagnostics.Process.Start(psi)!) p.WaitForExit();
            Assert.Equal("first\nsecond\n", File.ReadAllText(Path.Combine(dir, "out")));
            Assert.False(File.Exists(Path.Combine(dir, "t.next")));
            Assert.Equal(Activity.Busy, TabLog.Parse(File.ReadAllText(Path.Combine(dir, "t.log"))).Activity);
        }
        finally { TestShell.StopLeftovers(dir); Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// #315: a claude session without a turn is idle, not unknown, so the redraws claude writes on focus changes do not read as
    /// work. The real SessionStart hook prints nothing (its output would become context) and logs "ready"; a start prompt's busy wins.
    /// </summary>
    [Fact]
    public void SessionStartHookMakesAFreshClaudeSessionIdle()
    {
        var start = System.Text.Json.JsonDocument.Parse(TabSession.HooksJson("/s/tab1.log")).RootElement.GetProperty("hooks").GetProperty("SessionStart")[0];
        Assert.Equal("startup|resume|clear", start.GetProperty("matcher").GetString());

        const string Fresh = "1000 start pid=1 starttime=2\n1001 cli-start events=0\n1002 input-ready protocol=2\n";
        Assert.Equal(Activity.Unknown, TabLog.Parse(Fresh).Activity);
        var ready = TabLog.Parse(Fresh + "1003 ready\n1004 focus-in\n1005 focus-out\n");
        Assert.Equal(Activity.Idle, ready.Activity);
        Assert.Null(ready.IdleAt); // auto-clear and the orchestra reload count from real turns only
        Assert.Equal(Activity.Busy, TabLog.Parse(Fresh + "1003 busy\n1004 ready\n").Activity);
        Assert.Equal(Activity.Busy, TabLog.Parse(Fresh + "1003 ready\n1004 busy\n").Activity);
        Assert.Equal(Activity.Unknown, TabLog.Parse(Fresh + "1003 ready\n1004 cli-start events=0\n").Activity); // a new CLI starts over

        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-ready").FullName;
        try
        {
            var log = Path.Combine(dir, "t.log");
            var command = System.Text.Json.JsonDocument.Parse(TabSession.HooksJson(log)).RootElement.GetProperty("hooks")
                .GetProperty("SessionStart")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
            var psi = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardInput = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            using var p = System.Diagnostics.Process.Start(psi)!;
            // The hook never reads its input and may already have exited: a write could fail with a broken pipe (flaky, #320).
            try { p.StandardInput.Write("{\"source\":\"startup\"}"); p.StandardInput.Close(); }
            catch (IOException) { }
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            Assert.Equal("", output);
            Assert.Equal(Activity.Idle, TabLog.Parse(File.ReadAllText(log)).Activity);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>#233: a log that cannot be written leaves both hooks silent with exit 0; a writable one still gets its line.</summary>
    [LinuxFact]
    public void HooksStaySilentAndSucceedWhenTheLogCannotBeWritten()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-hook").FullName;
        try
        {
            foreach (var (log, writable) in new[] { (Path.Combine(dir, "missing", "t.log"), false), (Path.Combine(dir, "t.log"), true) })
            {
                var hooks = System.Text.Json.JsonDocument.Parse(TabSession.HooksJson(log)).RootElement.GetProperty("hooks");
                foreach (var name in new[] { "UserPromptSubmit", "Stop" })
                {
                    var command = hooks.GetProperty(name)[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
                    var psi = new System.Diagnostics.ProcessStartInfo("sh") { WorkingDirectory = dir, RedirectStandardInput = true,
                        RedirectStandardError = true, RedirectStandardOutput = true };
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add(command);
                    using var p = System.Diagnostics.Process.Start(psi)!;
                    try
                    {
                        // A hook that ends without reading its input closes the pipe first under load (#278): not an error.
                        try { p.StandardInput.BaseStream.Write("{\"background_tasks\":[]}"u8); } catch (IOException) { }
                        try { p.StandardInput.Close(); } catch (IOException) { }
                        var error = p.StandardError.ReadToEnd();
                        p.StandardOutput.ReadToEnd();
                        Assert.True(p.WaitForExit(10_000));
                        Assert.Equal("", error);
                        Assert.Equal(0, p.ExitCode);
                    }
                    finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                }
                Assert.Equal(writable, File.Exists(log));
                if (writable) Assert.Equal(2, File.ReadAllLines(log).Length);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

public class TabActivityStatusTests
{
    [Fact]
    public void RunningActivityUsesRunningAndSuccessfulExitBecomesIdleWithRestart()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig()] });
        var tab = vm.Tabs[0];

        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.Equal(Loc.Get("tabstate.busy"), tab.StatusText);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal(Loc.Get("tabstate.idle"), tab.StatusText);
        tab.SetState(TabState.Running, null);
        Assert.Equal(Loc.Get("tabstate.unknownActivity"), tab.StatusText);

        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.CliExited, 0);
        Assert.Equal(Loc.Get("tabstate.idle"), tab.StatusText);
        Assert.True(tab.CanRestart);

        tab.SetState(TabState.CliExited, 1);
        Assert.Equal(Loc.Format("tabstate.CliExited", 1), tab.StatusText);
    }
}

[Collection(ConfigFileCollection.Name)]
public class TabOrderTests
{
    [Fact]
    public void MoveTabPersistsTheNewOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ConfigStore.UseFile(Path.Combine(root, "config.json"));
            var vm = new MainViewModel(new AppConfig
            {
                Tabs = [new TabConfig { Name = "Alpha" }, new TabConfig { Name = "Beta" }, new TabConfig { Name = "Gamma" }],
            });

            vm.MoveTab(0, 2);

            Assert.Equal(["Beta", "Gamma", "Alpha"], ConfigStore.Load().Tabs.Select(t => t.Name));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

public class FindRunningTabsTests
{
    private static string Session(string root, string name, params (string Id, string Log, TabConfig? Tab)[] tabs)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        foreach (var (id, log, tab) in tabs)
        {
            File.WriteAllText(Path.Combine(dir, id + ".log"), log);
            if (tab is not null)
                File.WriteAllText(Path.Combine(dir, id + ".tab.json"),
                    System.Text.Json.JsonSerializer.Serialize(tab, ConfigJsonContext.Default.TabConfig));
        }
        return dir;
    }

    // PID 10 runs since 100, PID 20 since 200; everything else is gone.
    private static long? Live(int pid) => pid switch { 10 => 100, 20 => 200, _ => null };

    [Fact]
    public void FindsOnlyLiveShellsWithTheirChoicesNewestSessionFirst()
    {
        var root = Directory.CreateTempSubdirectory("bs-find").FullName;
        try
        {
            var a = new TabConfig { Name = "a", Directory = "~/a", Llm = "codex", Model = "gpt-6-sol" };
            Session(root, "20261027-080000",
                ("tab1", "1 start pid=10 starttime=100\n2 cli-start\n", a),
                ("tab2", "1 start pid=11 starttime=5\n", new TabConfig { Name = "gone" }),          // process gone
                ("tab3", "1 start pid=20 starttime=999\n", new TabConfig { Name = "reused" }),      // PID reused
                ("tab4", "1 start pid=10 starttime=100\n2 exit\n", new TabConfig { Name = "exited" }),
                ("tab5", "1 start pid=10 starttime=100\n", null));                                 // no choices saved
            Session(root, "20261027-090000", ("tab1", "1 start pid=20 starttime=200\n3 busy\n", new TabConfig { Name = "b" }));

            var found = TabSession.FindRunning(root, Live);
            Assert.Equal(["b", "a"], found.Select(f => f.Tab.Name));
            Assert.Equal("gpt-6-sol", found[1].Tab.Model);
            Assert.Equal("tab1", found[1].Id);
            Assert.Empty(TabSession.FindRunning(root, null));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void EndedDiscoveryRequiresARecordedStartAndCheckableLiveness()
    {
        var root = Directory.CreateTempSubdirectory("bs-ended").FullName;
        try
        {
            Session(root, "20261105-090000",
                ("tab1", "1 start pid=11 starttime=5\n2 cli-start\n3 exit\n", new() { Name = "closed" }),
                ("tab2", "1 start pid=20 starttime=999\n2 cli-start\n", new() { Name = "reused" }),
                ("tab3", "1 start pid=10 starttime=100\n2 cli-start\n", new() { Name = "live" }),
                ("tab4", "", new() { Name = "never-started" }));
            var found = TabSession.FindRunning(root, Live, includeEnded: true);
            Assert.Equal(["live", "closed", "reused"], found.Select(t => t.Tab.Name));
            Assert.True(found[0].ShellAlive);
            Assert.All(found.Skip(1), tab => Assert.False(tab.ShellAlive));
            Assert.Empty(TabSession.FindRunning(root, null, includeEnded: true));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RecoveryRestoresClosedOrdinaryAndOrchestraTabsAndRestartsThemTogether()
    {
        var root = Directory.CreateTempSubdirectory("bs-ended-restart").FullName;
        var key = Guid.NewGuid().ToString("N");
        var plain = new TabConfig { Id = "plain-" + key, Name = "plain-" + key, Llm = "codex" };
        var orchestra = new TabConfig { Id = "orchestra-" + key, Name = "orchestra-" + key, Llm = "claude", Orkester = true };
        var live = new TabConfig { Id = "live-" + key, Name = "live-" + key, Llm = "codex" };
        try
        {
            Session(root, "20261105-080000",
                ("tab1", "1 start pid=10 starttime=100\n2 cli-start\n", live),
                ("tab2", "1 start pid=11 starttime=5\n2 exit\n", plain));
            Session(root, "20261105-090000",
                ("tab1", "1 start pid=12 starttime=6\n2 exit\n", plain),
                ("tab2", "1 start pid=13 starttime=7\n2 cli-start\n", orchestra),
                ("tab3", "1 start pid=14 starttime=8\n2 exit\n", live));
            var vm = new MainViewModel(new AppConfig { Tabs = [plain, orchestra, live, new() { Name = "never-" + key }] });
            var found = TabSession.FindRunning(root, Live, includeEnded: true);
            Assert.Equal(3, vm.RestoreTabs(found).Count);
            Assert.True(vm.Tabs[2].IsAlive); // Older live shell beats its newer closed history.
            Assert.Contains("080000", vm.Tabs[2].Session!.Directory);
            Assert.Null(vm.Tabs[0].Session); // Dead shells are not watched or reused.
            Assert.False(vm.Tabs[3].HasStatus);
            Assert.Equal(2, vm.RestartableCount);
            Assert.True(vm.CanRestartAll);
            Assert.Equal(Loc.Format("restartAll.label", 2), vm.RestartAllLabel);
            Assert.Empty(vm.RestoreTabs(found)); // Repeated recovery cannot attach or restart twice.
            Assert.Empty(TestTerminal.For(plain.Name)); // Recovery itself starts nothing.

            var plan = vm.PlanRestartAll();
            Assert.Equal([vm.Tabs[0], vm.Tabs[1]], plan.Now);
            Assert.Empty(plan.Busy);
            vm.RestartAll(plan, RestartChoice.Now);
            var request = Assert.Single(TestTerminal.For(plain.Name));
            Assert.Equal([plain.Name, orchestra.Name], request.Tabs.Select(t => t.Name));
            Assert.False(request.Tabs[0].Orkester);
            Assert.True(request.Tabs[1].Orkester);
            Assert.Empty(TestTerminal.For(live.Name));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CorruptTabFilesDoNotHideOtherTabs()
    {
        var root = Directory.CreateTempSubdirectory("bs-corrupt").FullName;
        try
        {
            var a = new TabConfig { Name = "a" };
            var b = new TabConfig { Name = "b" };
            var older = Session(root, "20261027-080000", ("tab1", "1 start pid=10 starttime=100\n", null), ("tab2", "1 start pid=10 starttime=100\n", a));
            File.WriteAllText(Path.Combine(older, "tab1.tab.json"), "");
            var newer = Session(root, "20261027-090000", ("tab1", "1 start pid=20 starttime=200\n", null), ("tab2", "1 start pid=20 starttime=200\n", b));
            File.WriteAllText(Path.Combine(newer, "tab1.tab.json"), "{\"Name\": \"trunc");
            Assert.Equal(["b", "a"], TabSession.FindRunning(root, Live).Select(f => f.Tab.Name));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void UnreadableLogGivesNullAndDoesNotHideOtherTabs()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // chmod has no effect there
        var root = Directory.CreateTempSubdirectory("bs-unreadable").FullName;
        var bad = "";
        try
        {
            var dir = Session(root, "s", ("tab1", "1 start pid=10 starttime=100\n", new TabConfig { Name = "bad" }),
                ("tab2", "1 start pid=10 starttime=100\n", new TabConfig { Name = "good" }));
            bad = Path.Combine(dir, "tab1.log");
            File.SetUnixFileMode(bad, UnixFileMode.None);
            Assert.Null(TabSession.Open(dir).ReadLog("tab1"));
            Assert.Equal(["good"], TabSession.FindRunning(root, Live).Select(f => f.Tab.Name));
        }
        finally
        {
            if (bad != "" && File.Exists(bad)) File.SetUnixFileMode(bad, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(root, recursive: true);
        }
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void CleanUpContinuesPastADirectoryItCannotHandle()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        var root = Directory.CreateTempSubdirectory("bs-clean-bad").FullName;
        var locked = "";
        try
        {
            locked = Session(root, "a-locked", ("tab1", "1 start pid=11 starttime=5\n", null));
            var dead = Session(root, "z-dead", ("tab1", "1 start pid=11 starttime=5\n", null));
            foreach (var d in new[] { locked, dead }) Directory.SetCreationTime(d, DateTime.Now.AddDays(-3));
            File.SetUnixFileMode(locked, UnixFileMode.None);
            TabSession.CleanUp(root, DateTime.Now, Live);
            Assert.False(Directory.Exists(dead));
        }
        finally
        {
            if (locked != "" && Directory.Exists(locked))
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SaveTabLeavesNoTemporaryFileAndIsFound()
    {
        var root = Directory.CreateTempSubdirectory("bs-save").FullName;
        try
        {
            var dir = Session(root, "s", ("tab1", "1 start pid=10 starttime=100\n", null));
            var session = TabSession.Open(dir);
            session.SaveTab("tab1", new TabConfig { Name = "old" });
            session.SaveTab("tab1", new TabConfig { Name = "saved" });
            Assert.Equal(["tab1.log", "tab1.tab.json"], Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).Where(n => n.StartsWith("tab1")).Order().ToArray());
            Assert.Equal(["saved"], TabSession.FindRunning(root, Live).Select(f => f.Tab.Name));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CleanUpKeepsOldSessionsWhoseTabsStillRun()
    {
        var root = Directory.CreateTempSubdirectory("bs-clean").FullName;
        try
        {
            var live = Session(root, "old-live", ("tab1", "1 start pid=10 starttime=100\n", null));
            var dead = Session(root, "old-dead", ("tab1", "1 start pid=11 starttime=5\n", null));
            foreach (var d in new[] { live, dead }) Directory.SetCreationTime(d, DateTime.Now.AddDays(-3));
            TabSession.CleanUp(root, DateTime.Now, Live);
            Assert.True(Directory.Exists(live));
            Assert.False(Directory.Exists(dead));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ReopenedSessionContinuesTheTabNumbers()
    {
        var root = Directory.CreateTempSubdirectory("bs-open").FullName;
        try
        {
            var dir = Session(root, "s", ("tab1", "", null), ("tab3", "", null));
            var session = TabSession.Open(dir);
            Assert.Equal("tab4", session.NewTrack()!.Id);
            Assert.Equal("tab3", session.Track("tab3").Id);
            Assert.True(File.Exists(Path.Combine(dir, "tab-lib.sh")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RunningTabMatchesByNameAndDirectoryAndStartSkipsIt()
    {
        var vm = new MainViewModel(new AppConfig { Tabs =
        [
            new TabConfig { Name = "a", Directory = "~/a" },
            new TabConfig { Name = "b", Directory = "~/b" },
        ] });
        Assert.Null(vm.Match(new TabConfig { Name = "a", Directory = "~/other" }));
        var a = vm.Match(new TabConfig { Name = "a ", Directory = "~/a" });
        Assert.Same(vm.Tabs[0], a);
        Assert.Equal(2, vm.ToStartCount);
        a!.LaunchedAs = a.ToConfig(forLaunch: true);
        a.SetState(TabState.Running, null);
        vm.TabsChanged();
        Assert.Null(vm.Match(new TabConfig { Name = "a", Directory = "~/a" }));   // already watched
        Assert.Equal(1, vm.ToStartCount);
        Assert.True(vm.CanLaunch);
        vm.Tabs[1].SetState(TabState.Starting, null);
        Assert.Equal(0, vm.ToStartCount);
        Assert.False(vm.CanLaunch);
        Assert.Equal(Loc.Get("launch.allRunning"), vm.LaunchLabel);
    }
}

public class ExitedRestartTests
{
    [Fact]
    public void RequiresCapabilityAndMatchingLiveIdentity()
    {
        var log = new TabLog(42, 123, true, 0, false, CanRestartExited: true);
        Assert.True(MainViewModel.CanRestartExited(log, _ => 123));
        Assert.False(MainViewModel.CanRestartExited(log, _ => 124));
        Assert.False(MainViewModel.CanRestartExited(log, _ => null));
        Assert.False(MainViewModel.CanRestartExited(log, null));
        Assert.False(MainViewModel.CanRestartExited(log with { Exited = true }, _ => 123));
        Assert.False(MainViewModel.CanRestartExited(log with { CanRestartExited = false }, _ => 123));
        Assert.False(MainViewModel.CanRestartExited(log with { CliExit = null }, _ => 123));
    }

    [LinuxFact]
    public void WakeTakesBackARestartNoIdleShellCanReceive()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-wake").FullName;
        try
        {
            var track = new TabTrack(Path.Combine(root, "tab-lib.sh"), root, "tab1");
            var next = Path.Combine(root, "tab1.next");
            Assert.True(Launcher.WakeIdleShell(track, "Ubuntu", seconds: 1)); // nothing queued: nothing to deliver
            File.WriteAllText(next, "touch ran\n");
            Assert.False(Launcher.WakeIdleShell(track, "Ubuntu", seconds: 1));
            Assert.Empty(Directory.GetFiles(root, "tab1.next*")); // taken back, so it can never run later by surprise
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, true); }
    }

    [LinuxFact]
    public async Task WakeWaitsForASlowIdleShell()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/perl")) return;
        var root = Directory.CreateTempSubdirectory("booster-wake").FullName;
        // The sleeper leads its own process group (the wake sends HUP to the group). setsid forks when the caller
        // already leads a group, so its PID is not the sleeper's: perl records its own PID, then execs sleep. It also
        // restores the default HUP disposition, which a nohup-started test run would otherwise hand down as ignored.
        var pidFile = Path.Combine(root, "idle.pid");
        using var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("setsid")
        {
            ArgumentList = { "perl", "-e", "$SIG{HUP}='DEFAULT'; open F, '>', \"$ARGV[0].tmp\"; print F \"$$\\n\"; close F; rename \"$ARGV[0].tmp\", $ARGV[0]; exec 'sleep', '60'", pidFile },
        })!;
        System.Diagnostics.Process? idle = null;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(pidFile), 10000));
            idle = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(pidFile).Trim()));
            var track = new TabTrack(Path.Combine(root, "tab-lib.sh"), root, "tab1");
            File.WriteAllText(Path.Combine(root, "tab1.next"), "touch ran\n");
            var wake = Task.Run(() => Launcher.WakeIdleShell(track, "Ubuntu"));
            await Task.Delay(2500); // longer than the old 2 s wait
            Assert.False(wake.IsCompleted);
            var start = File.ReadAllText($"/proc/{idle.Id}/stat").Split(") ")[1].Split(' ')[19];
            File.WriteAllText(Path.Combine(root, "tab1.next.idle"), $"{idle.Id} {start}\n");
            Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(idle.WaitForExit(10000)); // woken with HUP
            Assert.True(File.Exists(Path.Combine(root, "tab1.next"))); // left for bs_next
        }
        finally
        {
            try { if (idle is { HasExited: false }) idle.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            idle?.Dispose();
            if (!launcher.HasExited) launcher.Kill(entireProcessTree: true);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrLegacyLibraryStillLeavesInteractiveShell(bool legacy)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-legacy-shell").FullName;
        var lib = Path.Combine(root, "tab-lib.sh");
        if (legacy) File.WriteAllText(lib, TabSession.Lib.Replace("bs_shell()", "bs_legacy_shell()"));
        var tab = new TabConfig { Llm = "codex", Directory = root };
        var body = "codex() { touch cli-ran; }\nexport -f codex\n" + Launcher.TabScript(tab, track: new TabTrack(lib, root, "tab1"));
        Assert.DoesNotContain(';', Launcher.TabScript(tab, track: new TabTrack(lib, root, "tab1")));
        var psi = new System.Diagnostics.ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = System.Diagnostics.Process.Start(psi)!;
        try
        {
            if (legacy) Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "tab1.log"))
                && TabLog.Parse(File.ReadAllText(Path.Combine(root, "tab1.log"))).CliExit == 0, 30000));
            process.StandardInput.WriteLine("touch shell-ran && exit");
            process.StandardInput.Flush();
            Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "shell-ran")), 30000));
            Assert.True(process.WaitForExit(30000));
            Assert.True(File.Exists(Path.Combine(root, "cli-ran")));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    [LinuxTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RealPtyRestartsExitedCliInOriginalShellAndCanStillClose(bool resume, bool slowRcRestartAtOnce)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-restart-pty").FullName;
        // #63: a ~/.bashrc slower than the old 2 s wake, and restarts right after cli-exit, while the idle shell still starts.
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"), "sleep 4\n");
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack()!;
        var tab = new TabConfig { Llm = "codex", Directory = session.Directory };
        var body = "codex() { printf '%s\\n' \"$*\" >> cli-args; }\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        var psi = new System.Diagnostics.ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root, home: slowRcRestartAtOnce ? home : null);
        using var process = System.Diagnostics.Process.Start(psi)!;
        // Drain the terminal's output (each start shows the animated logo, #242): a full pipe would block the tab.
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { CliExit: 0, CanRestartExited: true }, 30000));
            var idleFile = Path.Combine(session.Directory, track.Id + ".next.idle");
            var original = session.ReadLog(track.Id)!;
            // No CLI update: the fake codex is a function, and the real one on PATH must never be updated by a test.
            // Without the status channel (#248), whose Codex arguments TabChannelAgentTests covers, the exact arguments stay comparable.
            var vm = new MainViewModel(new AppConfig { Tabs = [tab], AutoUpdateClis = false, TabStatusChannel = false });
            var row = vm.Tabs[0];
            row.LaunchedAs = tab;
            row.Track = track;
            row.Session = session;
            row.SetState(TabState.CliExited, 0);
            row.Llm = "agy"; // Edited selections must not replace the original launched choices.
            for (var i = 0; i < 2; i++)
            {
                // One variant restarts only once the idle shell is really idle (it was woken with HUP), the other right
                // after cli-exit, while the idle shell still sources the slow ~/.bashrc (it then runs the queue itself).
                if (slowRcRestartAtOnce) Assert.False(File.Exists(idleFile), "the slow idle shell was already ready");
                else Assert.True(SpinWait.SpinUntil(() => File.Exists(idleFile), 60000), "idle shell never became ready");
                vm.Restart(row, resume);
                Assert.True(row.Restarting);
                Assert.Same(track, row.Track);
                Assert.Same(session, row.Session);
                Assert.Same(tab, row.LaunchedAs);
                Assert.True(SpinWait.SpinUntil(() => File.ReadAllLines(Path.Combine(session.Directory, "cli-args")).Length == i + 2
                    && session.ReadLog(track.Id)?.CliExit == 0, 30000), File.ReadAllText(Path.Combine(session.Directory, track.Id + ".log")));
                var log = session.ReadLog(track.Id)!;
                Assert.Equal(original.Pid, log.Pid);
                Assert.Equal(original.StartTime, log.StartTime);
                Assert.False(log.Exited);
                // The poll sees the new cli-start (#310): the row leaves Restarting and can be restarted again.
                Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(row, TabState.CliExited, log, DateTime.UtcNow));
                Assert.False(row.Restarting);
            }
            // The queue is empty and the tab idle again: each restart started exactly one CLI.
            Assert.True(SpinWait.SpinUntil(() => File.Exists(idleFile), 60000), "idle shell never became ready");
            Assert.False(File.Exists(Path.Combine(session.Directory, track.Id + ".next")));
            var args = File.ReadAllLines(Path.Combine(session.Directory, "cli-args"));
            Assert.Equal(3, args.Length);
            Assert.Equal(resume ? "resume --last -c tui.auto_recap=false" : "-c tui.auto_recap=false", args[1]);
            Assert.Equal(3, File.ReadAllLines(Path.Combine(session.Directory, track.Id + ".log")).Count(l => l.Contains(" cli-start")));
            Launcher.RunTabControl(Launcher.CloseTabScript(original.Pid!.Value, original.StartTime!.Value, exitCleanly: true), "Ubuntu");
            Assert.True(process.WaitForExit(30000));
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }
}
