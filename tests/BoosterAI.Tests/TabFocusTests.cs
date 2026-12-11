using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The active tab and "You're typing…" (#302): bs_pty logs the terminal's focus reports, the log parsing and the pick across
/// tabs, the typing window, the rows, a real poll, and bs_pty itself on a pseudo-terminal.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabFocusTests : IDisposable
{
    private const string E = "\u001b";
    private readonly string _root = Directory.CreateTempSubdirectory("bs-focus").FullName;

    public TabFocusTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => TestFolder.Delete(_root);

    [Fact]
    public void FocusReportsAreReadFromTheLog()
    {
        Assert.Null(TabLog.Parse("100 cli-start\n200 busy\n300 input-typed\n").FocusInAt);
        Assert.Equal(200, TabLog.Parse("100 cli-start\n200 focus-in\n300 busy\n").FocusInAt);
        var lost = TabLog.Parse("100 cli-start\n200 focus-in\n300 focus-out\n");
        Assert.Null(lost.FocusInAt);
        Assert.Equal(300, lost.FocusOutAt);
        var back = TabLog.Parse("100 cli-start\n200 focus-in\n300 focus-out\n400 focus-in\n");
        Assert.Equal(400, back.FocusInAt);
        Assert.Equal(300, back.FocusOutAt);
        // A CLI start, a CLI exit or the tab's exit ends what the old CLI's reports said.
        Assert.Null(TabLog.Parse("100 cli-start\n200 focus-in\n300 cli-start\n").FocusInAt);
        Assert.Null(TabLog.Parse("100 cli-start\n200 focus-out\n300 cli-start\n").FocusOutAt);
        Assert.Null(TabLog.Parse("100 cli-start\n200 focus-in\n300 cli-exit rc=0\n").FocusInAt);
        Assert.Null(TabLog.Parse("100 cli-start\n200 focus-in\n300 exit\n").FocusInAt);
        // Focus is no key: it neither ends a permission prompt nor counts as typing.
        var prompt = TabLog.Parse("100 cli-start\n200 busy\n300 approval\n400 focus-in\n");
        Assert.Equal(300, prompt.ApprovalAt);
        Assert.Null(prompt.InputTypedAt);
    }

    private static (string Row, TabState State, TabLog? Log) Tab(string row, string log, TabState state = TabState.Running) =>
        (row, state, TabLog.Parse("10 cli-start\n" + log));

    [Fact]
    public void TheLatestFocusInWinsAndTheWindowLosingFocusClearsIt()
    {
        // No focus reports at all (a CLI without ?1004h, or not under bs_pty): no tab is ever marked.
        Assert.Null(ActiveTab.Pick([Tab("a", "20 busy\n"), Tab("b", "30 idle\n"), ("c", TabState.Running, null)]));
        Assert.Equal("a", ActiveTab.Pick([Tab("a", "5000 focus-in\n"), Tab("b", "30 idle\n")]));
        // Two tabs still say focus-in (one missed its focus-out): only the latest counts.
        Assert.Equal("b", ActiveTab.Pick([Tab("a", "5000 focus-in\n"), Tab("b", "9000 focus-in\n")]));
        // Switching tabs: the old tab's focus-out may be logged a moment after the new tab's focus-in.
        Assert.Equal("b", ActiveTab.Pick([Tab("a", "5000 focus-in\n9020 focus-out\n"), Tab("b", "9000 focus-in\n")]));
        // The focused tab's own focus-out: the terminal window lost the focus, nothing is marked.
        Assert.Null(ActiveTab.Pick([Tab("a", "5000 focus-in\n9020 focus-out\n"), Tab("b", "9000 focus-in\n20000 focus-out\n")]));
        // ... also when an older tab never logged its focus-out.
        Assert.Null(ActiveTab.Pick([Tab("a", "5000 focus-in\n"), Tab("b", "9000 focus-in\n20000 focus-out\n")]));
        // A tab whose CLI does not run is never active, and its reports do not count.
        Assert.Null(ActiveTab.Pick([Tab("a", "9000 focus-in\n", TabState.CliExited), Tab("b", "30 idle\n")]));
        Assert.Equal("a", ActiveTab.Pick([Tab("a", "5000 focus-in\n"), Tab("b", "9000 focus-in\n20000 focus-out\n", TabState.Closed)]));
    }

    [Fact]
    public void TypingShowsForAFewSecondsAfterANewKeyIsSeen()
    {
        var t0 = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var watch = new TypingWatch();
        // The first reading of a track is the baseline: an old key (a tab found running) is never shown as typing.
        Assert.False(watch.Observe("tab1", 1_000, t0));
        Assert.False(watch.IsTyping(t0));
        Assert.False(watch.Observe("tab1", 1_000, t0.AddSeconds(2)));
        Assert.False(watch.IsTyping(t0.AddSeconds(2)));
        // A newer key: typing from the poll that saw it, on BoosterAI's clock, whatever the key time says (tab clock).
        Assert.True(watch.Observe("tab1", 999_999_000, t0.AddSeconds(4)));
        Assert.True(watch.IsTyping(t0.AddSeconds(4)));
        Assert.Equal(TypingWatch.Window, watch.Remaining(t0.AddSeconds(4)));
        // Steady typing: each poll sees a newer key and the window starts over, so it never flickers.
        Assert.False(watch.Observe("tab1", 999_999_900, t0.AddSeconds(6)));
        Assert.True(watch.IsTyping(t0.AddSeconds(9)));
        Assert.False(watch.IsTyping(t0.AddSeconds(10)));
        Assert.Null(watch.Remaining(t0.AddSeconds(10)));
        // The same key time again is no new key; nor is a cleared one (cli-start).
        Assert.False(watch.Observe("tab1", 999_999_900, t0.AddSeconds(12)));
        Assert.False(watch.Observe("tab1", null, t0.AddSeconds(14)));
        Assert.False(watch.IsTyping(t0.AddSeconds(14)));
        // The first key after a CLI start shows.
        Assert.True(watch.Observe("tab1", 50, t0.AddSeconds(16)));
        // A new track (restart, relaunch) starts with a baseline again.
        Assert.False(watch.Observe("tab2", 60, t0.AddSeconds(17)));
        Assert.False(watch.IsTyping(t0.AddSeconds(17)));
    }

    private (MainViewModel Vm, TabViewModel[] Rows) Setup()
    {
        var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude" }, new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "claude" }],
        });
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var row in vm.Tabs)
        {
            row.LaunchedAs = row.ToConfig(forLaunch: true);
            row.Session = session;
            row.Track = session.NewTrack();
            row.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return (vm, vm.Tabs.ToArray());
    }

    [Fact]
    public void TheRowsShowTheActiveTabAndTypingWithoutReplacingTheirStatus()
    {
        var (vm, rows) = Setup();
        var (atlas, boreal) = (rows[0], rows[1]);
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        vm.FocusClock = () => now;
        List<(TabViewModel, TabState, TabLog?)> Poll(string a, string b) =>
            [(atlas, TabState.Running, TabLog.Parse("10 cli-start\n20 idle\n" + a)), (boreal, TabState.Running, TabLog.Parse("10 cli-start\n20 idle\n" + b))];

        vm.UpdateFocus(Poll("", ""));
        Assert.False(atlas.IsActiveTab || boreal.IsActiveTab || atlas.IsTyping || boreal.IsTyping);
        Assert.Equal("/srv/atlas", atlas.NameTip);

        var raised = new List<string>();
        boreal.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);
        vm.UpdateFocus(Poll("100 focus-in\n", "200 focus-in\n300 input-typed\n"));
        Assert.False(atlas.IsActiveTab);
        Assert.True(boreal.IsActiveTab);
        Assert.True(boreal.IsTyping);
        Assert.Contains(nameof(TabViewModel.IsActiveTab), raised);
        Assert.Equal("/srv/boreal\nActive tab: has the keyboard focus in the terminal.", boreal.NameTip);
        Assert.Equal("You're typing…", boreal.TypingText);
        // Typing never takes the status's place: the tab still says Idle with its ring.
        Assert.Equal("Idle", boreal.StatusText);
        Assert.Equal(StatusDotKind.Idle, boreal.StatusDot);

        // The window passes between polls: the UI timer's refresh ends it.
        now = now.AddSeconds(5);
        vm.RefreshTyping();
        Assert.False(boreal.IsTyping);
        Assert.True(boreal.IsActiveTab);

        // Typing beside a waiting permission prompt leaves its status as it is.
        boreal.SetApproval(400, null);
        vm.UpdateFocus(Poll("100 focus-in\n", "200 focus-in\n300 input-typed\n500 input-typed\n"));
        Assert.True(boreal.IsTyping);
        Assert.Equal("Waiting for approval", boreal.StatusText);
        boreal.SetApproval(null, null);

        // The terminal window loses the focus: no row is marked.
        vm.UpdateFocus(Poll("100 focus-in\n", "200 focus-in\n300 input-typed\n500 input-typed\n5000 focus-out\n"));
        Assert.False(atlas.IsActiveTab || boreal.IsActiveTab);

        // Focus back, then the CLI exits: an exited or failed tab is neither active nor typing.
        vm.UpdateFocus(Poll("100 focus-in\n", "7000 focus-in\n8000 input-typed\n"));
        Assert.True(boreal.IsActiveTab && boreal.IsTyping);
        boreal.SetState(TabState.CliExited, 1);
        Assert.False(boreal.IsActiveTab || boreal.IsTyping);
        Assert.Equal("Exited · error 1", boreal.StatusText);
    }

    /// <summary>A real poll (Linux: the test process stands in for the live shells) reads the focus reports from the tab logs.</summary>
    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task APollMarksTheTabWithTheLatestFocusIn()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, rows) = Setup();
        // The poll alone: the log watcher would apply the same appends on pool threads while the poll runs, and a reading
        // it applied mid-poll keeps the poll from picking (newerFastReading), so the asserts would race it (#480).
        // AnAppendedFocusReportMarksTheRowWithoutAPoll covers the watcher; this test covers what the poll reads.
        vm.WatchTabLogs = false;
        var pid = Environment.ProcessId;
        var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
        string Log(TabViewModel row) => Path.Combine(row.Session!.Directory, row.Track!.Id + ".log");
        foreach (var row in rows)
        {
            row.LaunchedAt = DateTime.UtcNow;
            File.WriteAllText(Log(row), $"1 start pid={pid} starttime={start}\n2 cli-start\n3 idle\n");
        }
        async Task Poll() { vm.Poll(); await vm.PollTask; }

        try
        {
            await Poll();
            Assert.All(rows, r => Assert.False(r.IsActiveTab));
            File.AppendAllText(Log(rows[0]), "100 focus-in\n");
            File.AppendAllText(Log(rows[1]), "200 focus-in\n");
            await Poll();
            Assert.False(rows[0].IsActiveTab);
            Assert.True(rows[1].IsActiveTab);
            File.AppendAllText(Log(rows[1]), "5000 focus-out\n");
            await Poll();
            Assert.All(rows, r => Assert.False(r.IsActiveTab));
        }
        finally { vm.Dispose(); }
    }

    private static bool Wait(Func<bool> done, int ms = 5000)
    {
        for (var waited = 0; waited < ms && !done(); waited += 10) Thread.Sleep(10);
        return done();
    }

    /// <summary>#320: an append to a tab's log reaches the callback once per debounce window, for that tab only; Dispose stops it.</summary>
    [Fact]
    public void TheLogWatcherReportsAnAppendedTabOnceAndStopsWhenDisposed()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "watch")).FullName;
        var seen = new List<string>();
        var watcher = TabLogWatcher.TryStart(dir, TimeSpan.FromMilliseconds(30), id => { lock (seen) seen.Add(id); });
        Assert.NotNull(watcher);
        File.WriteAllText(Path.Combine(dir, "tab1.log"), "1 start\n");
        File.WriteAllText(Path.Combine(dir, "other.txt"), "x");
        Assert.True(Wait(() => { lock (seen) return seen.Contains("tab1"); }));
        // Many appends inside one window are one reaction.
        lock (seen) seen.Clear();
        for (var i = 0; i < 5; i++) File.AppendAllText(Path.Combine(dir, "tab1.log"), $"{i} busy\n");
        Assert.True(Wait(() => { lock (seen) return seen.Count > 0; }));
        Thread.Sleep(200);
        lock (seen) Assert.All(seen, id => Assert.Equal("tab1", id));
        watcher!.Dispose();
        lock (seen) seen.Clear();
        File.AppendAllText(Path.Combine(dir, "tab1.log"), "9 idle\n");
        watcher.Notify("tab1.log"); // a notification that raced with Dispose schedules nothing
        Thread.Sleep(300);
        lock (seen) Assert.Empty(seen);
        watcher.Dispose();
    }

    /// <summary>#320: the real watcher path: a focus-in appended to the log marks the row and a focus-out unmarks it, without a poll.</summary>
    [Fact]
    public void AnAppendedFocusReportMarksTheRowWithoutAPoll()
    {
        var (vm, rows) = Setup();
        string Log(TabViewModel row) => Path.Combine(row.Session!.Directory, row.Track!.Id + ".log");
        foreach (var row in rows) File.WriteAllText(Log(row), "1 start\n2 cli-start\n3 idle\n");
        try
        {
            vm.EnsureLogWatchers(rows.Select(r => r.Session!).Distinct());
            File.AppendAllText(Log(rows[0]), "100 focus-in\n");
            Assert.True(Wait(() => rows[0].IsActiveTab));
            File.AppendAllText(Log(rows[1]), "200 focus-in\n");
            Assert.True(Wait(() => rows[1].IsActiveTab && !rows[0].IsActiveTab));
            // The window leaves the terminal: the focused tab's focus-out more than a second after its focus-in.
            File.AppendAllText(Log(rows[1]), "5000 focus-out\n");
            Assert.True(Wait(() => !rows[1].IsActiveTab));
            Assert.False(rows[0].IsActiveTab);
        }
        finally { vm.Dispose(); }
        // Disposed with the session's owner: a later append changes nothing.
        File.AppendAllText(Log(rows[0]), "9000 focus-in\n");
        Thread.Sleep(400);
        Assert.False(rows[0].IsActiveTab);
    }

    /// <summary>#320: the fast path reads a log tail and replays only the focus lines; a tail without any keeps the poll's reading.</summary>
    [Fact]
    public void ALogTailUpdatesTheFocusTimesAndAPollThatRacedItDoesNotUndoThem()
    {
        var (vm, rows) = Setup();
        var session = rows[0].Session!;
        var id = rows[0].TrackId!;
        vm.ApplyLogTail(session, id, "50 busy\n60 input-typed\n");
        Assert.False(rows[0].IsActiveTab);
        vm.ApplyLogTail(session, id, "100 focus-in\n110 busy\n");
        Assert.True(rows[0].IsActiveTab);
        vm.ApplyLogTail(session, id, "120 idle\n");
        Assert.True(rows[0].IsActiveTab);
        vm.ApplyLogTail(session, id, "100 focus-in\n5000 focus-out\n");
        Assert.False(rows[0].IsActiveTab);
        vm.ApplyLogTail(session, id, "6000 focus-in\n");
        Assert.True(rows[0].IsActiveTab);
        vm.ApplyLogTail(session, id, "7000 cli-start\n");
        Assert.False(rows[0].IsActiveTab);
        // A poll that began before the change is not allowed to overwrite it.
        vm.ApplyLogTail(session, id, "8000 focus-in\n");
        vm.UpdateFocus([(rows[0], TabState.Running, TabLog.Parse("1 cli-start\n"))], newerFastReading: true);
        Assert.True(rows[0].IsActiveTab);
        vm.UpdateFocus([(rows[0], TabState.Running, TabLog.Parse("1 cli-start\n"))]);
        Assert.False(rows[0].IsActiveTab);
    }

    /// <summary>bs_pty's keys() (the text that ships in tab-lib.sh) reports the last focus report of a read, also one split over two reads.</summary>
    [LinuxFact]
    public void KeysReportTheLastFocusReport()
    {
        if (!OperatingSystem.IsLinux() || !OnPath("python3")) return;
        var lib = TabSession.Lib;
        var start = lib.IndexOf("rep = re.compile(", StringComparison.Ordinal);
        var end = lib.IndexOf("\ndef key(", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        (string[] Reads, bool Typed, string Focus)[] cases =
        [
            (["a"], true, "None"),
            ([E + "[I"], false, "True"),
            ([E + "[O"], false, "False"),
            ([E + "[I" + E + "[O"], false, "False"),
            ([E + "[O" + E + "[24;80R" + E + "[I"], false, "True"),
            (["x" + E + "[I"], true, "True"),
            ([E + "[", "I"], false, "True"),
            ([E + "OI"], true, "None"), // SS3 I (keypad Tab in some terminals) is a key, not a focus report.
            ([E + "[1;5I"], true, "None"),
        ];
        var driver = string.Join("\n",
            "import re, sys",
            lib[start..end],
            "for line in sys.stdin.read().splitlines():",
            "    typed, held, focus = False, b\"\", None",
            "    for read in line.split(\" \"):",
            "        t, held, f = keys(held + bytes.fromhex(read))",
            "        typed = typed or t",
            "        focus = focus if f is None else f",
            "    print(int(typed), focus)");
        var psi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(driver);
        using var process = System.Diagnostics.Process.Start(psi)!;
        try
        {
            static string Hex(string s) => Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(s));
            process.StandardInput.Write(string.Join("\n", cases.Select(c => string.Join(" ", c.Reads.Select(Hex)))) + "\n");
            process.StandardInput.Close();
            var got = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(process.WaitForExit(10000));
            Assert.Equal(cases.Select(c => (c.Typed ? "1 " : "0 ") + c.Focus), got);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// On a real pseudo-terminal: focus reports, also one split over two writes, reach the CLI byte for byte; the log gets
    /// focus-in / focus-out only when the focus changed, and no input-typed for them.
    /// </summary>
    [LinuxFact]
    public void TheTabLogsFocusChangesAndForwardsTheReportsUnchanged()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script") || !OnPath("python3")) return;
        var root = Directory.CreateTempSubdirectory("booster-focus-pty").FullName;
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack(autoClear: true)!;
        var tab = new TabConfig { Llm = "claude", Directory = session.Directory };
        // In, in again (no change), a terminal reply, out split over two writes, out again, in: three changes.
        string[] writes = [E + "[I", E + "[I", E + "[?62;22c", E + "[", "O", E + "[O", E + "[I"];
        var sent = string.Concat(writes);
        var body = "claude() { stty raw -echo; : > ready; head -c " + sent.Length + " > got; sleep 1; }\nexport -f claude\n" + Launcher.TabScript(tab, track: track);
        var psi = new System.Diagnostics.ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = System.Diagnostics.Process.Start(psi)!;
        var log = Path.Combine(session.Directory, track.Id + ".log");
        string[] Focus() => File.ReadAllLines(log).Select(l => l.Split(' ')).Where(p => p.Length == 2 && p[1].StartsWith("focus-", StringComparison.Ordinal))
            .Select(p => p[1]).ToArray();
        void Send(string s) { process.StandardInput.Write(s); process.StandardInput.Flush(); }
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { InputReady: true } && File.Exists(Path.Combine(session.Directory, "ready")), 30000));
            foreach (var w in writes) { Send(w); Thread.Sleep(150); }
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { CliExit: 0 }, 30000));
            Assert.Equal(["focus-in", "focus-out", "focus-in"], Focus());
            Assert.DoesNotContain(" input-typed", File.ReadAllText(log));
            Assert.Equal(sent, File.ReadAllText(Path.Combine(session.Directory, "got")));
            // The CLI exited: the log no longer says the tab has the focus.
            Assert.Null(session.ReadLog(track.Id)!.FocusInAt);
            Send("exit\n");
            Assert.True(process.WaitForExit(30000));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Which tabs run under bs_pty (#307): every interactive agent, with input requests ("input") only for an interactive claude with
    /// auto-clear or the orchestra on (#374: no longer for every claude, since the usage detail view's command box is gone), and
    /// focus-only ("focus") for all others; Run once and shell tabs never.
    /// </summary>
    [Fact]
    public void EveryInteractiveAgentRunsUnderBsPtyAndOnlyClaudeTakesRequests()
    {
        var on = new TabTrack("/s/tab-lib.sh", "/s", "tab1", AutoClear: true);
        var off = on with { AutoClear = false };
        var claude = new TabConfig { Llm = "claude" };
        Assert.Contains("' input && ", Launcher.TabScript(claude, track: on));
        Assert.Contains("' input && ", Launcher.TabScript(new TabConfig { Llm = "claude", Orkester = true }, track: off));
        Assert.Contains("' focus && ", Launcher.TabScript(claude, track: off));
        Assert.Contains("' focus || {", Launcher.RestartScript(claude, off, resume: true));
        Assert.Contains("' focus && ", Launcher.TabScript(claude, InstallPrompt, off));
        foreach (var llm in new[] { "codex", "agy", "aider", "interpreter", "openhands" })
            foreach (var track in new[] { on, off })
                foreach (var orkester in new[] { false, true })
                {
                    var tab = new TabConfig { Llm = llm, Orkester = orkester };
                    foreach (var script in new[] { Launcher.TabScript(tab, track: track), Launcher.RestartScript(tab, track, resume: false),
                        Launcher.RestartScript(tab, track, resume: true), Launcher.TabScript(tab, InstallPrompt, track) })
                    {
                        Assert.Contains("' focus", script);
                        Assert.DoesNotContain("' input", script);
                        Assert.DoesNotContain(';', script);
                    }
                }
        // Run once (claude/agy -p under bs_stream, codex exec, aider -m, openhands --headless) and a shell: no bs_pty at all.
        foreach (var llm in new[] { "claude", "codex", "agy", "aider", "openhands" })
        {
            var once = Launcher.TabScript(new TabConfig { Llm = llm }.WithOnce(), track: on);
            Assert.DoesNotContain("' focus", once);
            Assert.DoesNotContain("' input", once);
        }
        var shell = Launcher.TabScript(new TabConfig { Llm = Catalog.ShellOnly }, track: on);
        Assert.Contains("bs_run 'bash'", shell);
        Assert.DoesNotContain("' focus", shell);
        // A resumed Run once tab is interactive (#255) and is watched too.
        Assert.Contains("' focus", Launcher.RestartScript(new TabConfig { Llm = "codex" }.WithOnce(), on, resume: true));
    }

    private const string InstallPrompt = "install the orchestra";

    /// <summary>
    /// bs_pty in focus-only mode (#307) on a real pseudo-terminal, for agents that never ran under it before: a stub TUI turns focus
    /// reporting on, reads the keys raw and records window size changes. Focus changes and typing are logged, every byte reaches the
    /// CLI unchanged and its output reaches the tab, a resize is passed on, its exit code comes through, and an input request is
    /// neither read nor typed. Without python3 the tab runs as before, directly under script, and logs neither.
    /// </summary>
    [LinuxTheory]
    [InlineData("codex", true, false, true)]
    [InlineData("agy", true, true, true)]
    [InlineData("aider", false, false, true)]
    [InlineData("claude", false, false, true)]
    [InlineData("codex", true, false, false)]
    public void FocusOnlyTabsLogFocusAndTypingButTakeNoRequests(string llm, bool autoClear, bool orkester, bool python)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script") || !OnPath("python3")) return;
        var root = Directory.CreateTempSubdirectory("booster-focus-only").FullName;
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack(autoClear: autoClear)!;
        var tab = new TabConfig { Llm = llm, Directory = session.Directory, Orkester = orkester };
        string In(string name) => Path.Combine(session.Directory, name);
        string[] writes = [E + "[I", E + "[I", "hello", E + "[O", E + "[I"];
        const string last = "!";
        var sent = string.Concat(writes) + last;
        var script = Launcher.TabScript(tab, track: track);
        Assert.Contains("' focus && ", script);
        // The stub TUI: focus reports on (?1004h), raw keys, the size of its terminal on each SIGWINCH, its own output and exit code 7.
        var stub = llm + "() { trap " + Launcher.Quote("stty size >> " + Launcher.Quote(In("sizes"))) + " WINCH\nstty raw -echo\nprintf '\\033[?1004h'\n"
            + ": > " + Launcher.Quote(In("ready")) + "\nhead -c " + sent.Length + " > " + Launcher.Quote(In("got")) + "\nsleep 1\n"
            + "printf 'stub-out:%s\\n' \"$(od -An -tx1 " + Launcher.Quote(In("got")) + " | tr -d ' \\n')\"\nreturn 7\n}\nexport -f " + llm + "\n";
        // Without python3: command -v python3 fails in tab-lib.sh (a function, so the real python3 on PATH stays where it is).
        var noPython = python ? "" : "command() { if [ \"$1\" = -v ] && [ \"$2\" = python3 ]\nthen return 1\nfi\nbuiltin command \"$@\"\n}\n";
        var body = noPython + stub + "tty > " + Launcher.Quote(In("tabtty")) + "\n" + script;
        var psi = new System.Diagnostics.ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("stty rows 30 cols 101 && bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = System.Diagnostics.Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var log = In(track.Id + ".log");
        string[] Focus() => File.ReadAllLines(log).Select(l => l.Split(' ')).Where(p => p.Length == 2 && p[1].StartsWith("focus-", StringComparison.Ordinal))
            .Select(p => p[1]).ToArray();
        void Send(string s) { process.StandardInput.Write(s); process.StandardInput.Flush(); }
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(In("ready")) && File.Exists(In("tabtty")) && session.ReadLog(track.Id) is { CliStarted: true }, 30000));
            // An input request as auto-clear writes it: bs_pty in focus mode never reads, deletes or types it (it polls once a second
            // in input mode, so three seconds would have been plenty).
            session.RequestInput(track.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000, AutoClear.Command);
            var request = File.ReadAllText(In(track.Id + ".input"));
            foreach (var w in writes) { Send(w); Thread.Sleep(150); }
            // A window size change of the tab reaches the CLI's own terminal (bs_pty's SIGWINCH, or script's without python3).
            var stty = System.Diagnostics.Process.Start("stty", ["-F", File.ReadAllText(In("tabtty")).Trim(), "rows", "40", "cols", "120"])!;
            Assert.True(stty.WaitForExit(10000));
            Assert.Equal(0, stty.ExitCode);
            Thread.Sleep(3000);
            Send(last);
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { CliExit: not null }, 30000));
            Assert.Equal(7, session.ReadLog(track.Id)!.CliExit);
            Assert.Equal(sent, File.ReadAllText(In("got")));
            Assert.Contains("40 120", File.ReadAllText(In("sizes")));
            var text = File.ReadAllText(log);
            Assert.DoesNotContain(" input-ready", text);
            Assert.DoesNotContain(" input-sent", text);
            Assert.DoesNotContain(" input-skipped", text);
            Assert.Equal(request, File.ReadAllText(In(track.Id + ".input")));
            if (python)
            {
                Assert.Equal(["focus-in", "focus-out", "focus-in"], Focus());
                Assert.Contains(" input-typed", text);
            }
            else
            {
                Assert.Empty(Focus());
                Assert.DoesNotContain(" input-typed", text);
            }
            Send("exit\n");
            Assert.True(process.WaitForExit(30000));
            Assert.Contains("stub-out:" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(sent)), output.Result);
            // The tab's exit removes a pending request.
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(In(track.Id + ".input")), 5000));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }

    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));
}
