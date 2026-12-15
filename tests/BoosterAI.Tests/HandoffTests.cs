using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

/// <summary>
/// #375: the context handover when a tab switches agent. The digest is built from small synthetic transcripts of both formats
/// (neutral content, never a real transcript), and the setting's three modes decide which first prompt the restart sends.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class HandoffTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-handoff").FullName;
    private readonly string _language = Loc.Language;
    private const string Secret = "fixture-secret-value-0042";
    private static readonly long Since = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();
    private static string Iso(int minutes) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public HandoffTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestShell.StopLeftovers(_root);
        TestFolder.Delete(_root);
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);

    private (string Out, string Err, int Code) Bash(string script, Dictionary<string, string>? env = null)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        TestShell.Configure(process.StartInfo, _root);
        foreach (var (k, v) in env ?? []) process.StartInfo.Environment[k] = v;
        process.StartInfo.WorkingDirectory = _root;
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(script);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000)) throw new TimeoutException("The handover script did not finish.");
            return (output.Result, errors.Result, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            TestShell.StopLeftovers(_root);
        }
    }

    private string Home => Path.Combine(_root, "shell-home");

    /// <summary>A project with one commit and one changed file.</summary>
    private string Project()
    {
        var dir = Path.Combine(_root, "atlas project");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "readme.txt"), "hello\n");
        var r = Bash($"cd {Launcher.Quote(dir)} && git init -q && git add . && git -c user.name=Fixture -c user.email=fixture@example.invalid commit -qm 'Add the greeting page' && printf 'more\\n' >> readme.txt");
        Assert.True(r.Code == 0, r.Err);
        return dir;
    }

    private string ClaudeTranscript(string project, string name, int startMinutes)
    {
        var folder = Path.Combine(Home, ".claude", "projects", System.Text.RegularExpressions.Regex.Replace(project, "[^A-Za-z0-9]", "-"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".jsonl");
        string User(object content, int at, bool meta = false, bool side = false) =>
            Json(new { type = "user", isMeta = meta, isSidechain = side, cwd = project, timestamp = Iso(at), message = new { role = "user", content } });
        string Agent(object[] content, int at, bool side = false) =>
            Json(new { type = "assistant", isSidechain = side, cwd = project, timestamp = Iso(at), message = new { role = "assistant", content } });
        File.WriteAllLines(path,
        [
            Json(new { type = "mode", mode = "default", sessionId = name }),
            User("Add a greeting page to the " + name + " app", startMinutes),
            User("<local-command-caveat>Caveat text the CLI adds</local-command-caveat>", startMinutes, meta: true),
            Agent([new { type = "thinking", thinking = "private reasoning" }, new { type = "text", text = "I will add the greeting page first." }], startMinutes + 1),
            Agent([new { type = "tool_use", id = "t1", name = "Edit", input = new { } }], startMinutes + 1),
            User(new object[] { new { type = "tool_result", tool_use_id = "t1", content = "tool output body" } }, startMinutes + 1),
            Agent([new { type = "text", text = "The greeting page is added." }], startMinutes + 2),
            User("<task-notification>a background task finished</task-notification>", startMinutes + 3),
            User($"Use the key {Secret} for the test service", startMinutes + 3),
            Agent([new { type = "text", text = "Sidechain reply" }], startMinutes + 3, side: true),
            Agent([new { type = "text", text = "Done, the test service is configured." }], startMinutes + 4),
            User("<command-message>review</command-message>\n<command-name>/review</command-name>\n<command-args>main</command-args>", startMinutes + 5),
            Agent([new { type = "text", text = "Review finished: no findings." }], startMinutes + 6),
        ]);
        return path;
    }

    private string CodexRollout(string cwd, string day, string name, string marker)
    {
        var folder = Path.Combine(Home, ".codex", "sessions", day);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "rollout-" + name + ".jsonl");
        string Message(string role, string type, string text) =>
            Json(new { timestamp = Iso(-5), type = "response_item", payload = new { type = "message", role, content = new[] { new { type, text } } } });
        File.WriteAllLines(path,
        [
            Json(new { timestamp = Iso(-6), type = "session_meta", payload = new { id = name, timestamp = Iso(-6), cwd, cli_version = "0.0.0" } }),
            Message("developer", "input_text", "developer instructions"),
            Message("user", "input_text", "# AGENTS.md instructions for the project"),
            Message("user", "input_text", "<environment_context><cwd>x</cwd></environment_context>"),
            Message("user", "input_text", $"Fix the {marker} login form"),
            Json(new { timestamp = Iso(-5), type = "response_item", payload = new { type = "reasoning", summary = Array.Empty<object>() } }),
            Json(new { timestamp = Iso(-5), type = "response_item", payload = new { type = "function_call", name = "shell", arguments = "{}" } }),
            Message("assistant", "output_text", $"The {marker} login form is fixed and tested."),
            Message("user", "input_text", "Now commit it"),
            Message("assistant", "output_text", "Committed as the next commit."),
        ]);
        return path;
    }

    private void Events(string file, params object[] events) =>
        File.WriteAllLines(file, events.Select(Json));

    /// <summary>Runs the digest script as the restart step does; returns its exit code and the file (null when none).</summary>
    private (int Code, string? Text) Digest(string agent, string project, string events, string hint = "", Dictionary<string, string>? env = null, string mode = "")
    {
        var script = Path.Combine(_root, Handoff.ScriptFile);
        File.WriteAllText(script, Handoff.Script);
        var output = Path.Combine(_root, "tab1.handoff.md");
        var r = Bash($"python3 {Launcher.Quote(script)} {Launcher.Quote(output)} {agent} '' {Launcher.Quote(project)} {Since} {Launcher.Quote(events)} {Launcher.Quote(hint)} 'claude · claude-opus-5-5' 'codex · gpt-6.2-sol' {Launcher.Quote(mode)}", env);
        return (r.Code, File.Exists(output) ? File.ReadAllText(output) : null);
    }

    [LinuxFact]
    public void MaintenanceDigestNeverClaimsThatTheAgentSavedItsWork()
    {
        var project = Project();
        var events = Path.Combine(_root, "maintenance.events");
        File.WriteAllText(events, "");
        var result = Digest("agy", project, events, mode: "maintenance");
        Assert.Equal(0, result.Code);
        Assert.Contains("No agent save turn was run", result.Text);
        Assert.DoesNotContain("saved its work", result.Text);
        var prompt = ResumeContext.Prompt(new("tab1", "Atlas", "agy", DateTime.UtcNow, "/saved/state.md") { Maintenance = true });
        Assert.DoesNotContain("Close all", prompt);
        Assert.Contains("Unsaved process state is not restored", prompt);
    }

    [LinuxFact]
    public void ClaudeDigestHoldsPromptsRepliesStatusAndGitWithoutSecrets()
    {
        if (OperatingSystem.IsWindows()) return; // the digest runs in the tab's Linux
        var project = Project();
        var old = ClaudeTranscript(project, "older", -3000);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        ClaudeTranscript(project, "current", -8);
        var events = Path.Combine(_root, "tab1.events");
        Events(events,
            new { v = 1, at = Since - 60000, kind = "status", state = "working", text = "A status of the earlier CLI" },
            new { v = 1, at = Since + 1000, kind = "status", state = "blocked", text = "Waiting for the test service key" },
            new { v = 1, at = Since + 2000, kind = "question", id = "q1", text = "Which port should the test service use?", options = new[] { "8080" } });
        var (code, text) = Digest("claude", project, events, env: new() { ["FIXTURE_API_KEY"] = Secret });
        Assert.Equal(0, code);
        Assert.NotNull(text);
        Assert.StartsWith("# BoosterAI handover", text);
        Assert.Contains("from claude · claude-opus-5-5 to codex · gpt-6.2-sol", text);
        Assert.Contains("current.jsonl (claude)", text);
        Assert.Contains("Add a greeting page to the current app", text);
        Assert.Contains("I will add the greeting page first.", text);
        Assert.Contains("The greeting page is added.", text);
        Assert.Contains("/review main", text);
        Assert.Contains("Review finished: no findings.", text);
        Assert.Contains("- blocked: Waiting for the test service key", text);
        Assert.Contains("Open question: Which port should the test service use?", text);
        Assert.Contains("readme.txt", text);
        Assert.Contains("Add the greeting page", text);
        // The secret from the tab's environment is redacted; text the CLI adds itself, tool output, thinking, the sidechain,
        // the older session and the earlier CLI's status stay out.
        Assert.DoesNotContain(Secret, text);
        Assert.Contains("Use the key [redacted] for the test service", text);
        foreach (var absent in new[] { "task-notification", "Caveat text", "tool output body", "private reasoning", "Sidechain reply", "the older app", "earlier CLI" })
            Assert.DoesNotContain(absent, text);
        // Oldest first.
        Assert.True(text.IndexOf("greeting page first", StringComparison.Ordinal) < text.IndexOf("Review finished", StringComparison.Ordinal));
    }

    [LinuxFact]
    public void ClaudeDigestLeavesOutCancelledAndExpiredQuestionsButKeepsLiveOnes()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        ClaudeTranscript(project, "current", -8);
        var events = Path.Combine(_root, "tab1.events");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Events(events,
            new { v = 1, at = Since + 1000, kind = "question", id = "cancelled", text = "Withdrawn question?", options = new[] { "a" } },
            new { v = 1, at = Since + 1500, kind = "question-cancelled", id = "cancelled", question_at = Since + 1000 },
            new { v = 1, at = Since + 2000, kind = "question", id = "stale", text = "Stale cancel target?", options = new[] { "a" } },
            new { v = 1, at = Since + 2500, kind = "question-cancelled", id = "stale", question_at = Since + 1 },
            new { v = 1, at = Since + 3000, kind = "question", id = "expired", text = "Expired question?", options = new[] { "a" }, expires_at = now - 1000 },
            new { v = 1, at = Since + 4000, kind = "question", id = "future", text = "Future question?", options = new[] { "a" }, expires_at = now + 600000 });
        var (code, text) = Digest("claude", project, events);
        Assert.Equal(0, code);
        Assert.NotNull(text);
        Assert.DoesNotContain("Withdrawn question?", text);
        Assert.DoesNotContain("Expired question?", text);
        Assert.Contains("Open question: Stale cancel target?", text);
        Assert.Contains("Open question: Future question?", text);
    }

    [LinuxFact]
    public void ClaudeDigestPrefersTheTranscriptItsHookRecorded()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        ClaudeTranscript(project, "cleared", -9);
        var mine = ClaudeTranscript(project, "mine", -8);
        // Another session in the same directory, written later (another tab): the hook's path still wins.
        var other = ClaudeTranscript(project, "other", -2);
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddMinutes(1));
        var hint = Path.Combine(_root, "tab1.transcript");
        File.WriteAllText(hint, mine + "\n");
        var (code, text) = Digest("claude", project, Path.Combine(_root, "none.events"), hint);
        Assert.Equal(0, code);
        Assert.Contains("the mine app", text);
        Assert.DoesNotContain("the other app", text);
    }

    [LinuxFact]
    public void TheSessionStartHookRecordsTheTranscriptPath()
    {
        if (OperatingSystem.IsWindows()) return;
        var log = Path.Combine(_root, "tab1.log");
        var settings = JsonDocument.Parse(TabSession.HooksJson(log));
        var command = settings.RootElement.GetProperty("hooks").GetProperty("SessionStart")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
        var input = Path.Combine(_root, "hook-input.json");
        File.WriteAllText(input, Json(new { session_id = "s1", transcript_path = "/home/me/.claude/projects/-x/s1.jsonl", source = "clear" }));
        var r = Bash("bash -c " + Launcher.Quote(command) + " < " + Launcher.Quote(input));
        Assert.Equal(("", 0), (r.Out, r.Code));
        Assert.Equal("/home/me/.claude/projects/-x/s1.jsonl", File.ReadAllText(Path.Combine(_root, "tab1.transcript")).Trim());
        Assert.EndsWith(" ready source=clear", File.ReadAllText(log).Trim());
    }

    [LinuxFact]
    public void CodexDigestMatchesTheRolloutOfTheTabsDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        var day = DateTime.Now.ToString("yyyy/MM/dd");
        CodexRollout(project, day, "mine", "atlas");
        var other = CodexRollout(Path.Combine(_root, "elsewhere"), day, "other", "boreal");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddMinutes(1));
        var (code, text) = Digest("codex", project, Path.Combine(_root, "none.events"));
        Assert.Equal(0, code);
        Assert.Contains("rollout-mine.jsonl (codex)", text);
        Assert.Contains("Fix the atlas login form", text);
        Assert.Contains("The atlas login form is fixed and tested.", text);
        Assert.Contains("Now commit it", text);
        Assert.Contains("Committed as the next commit.", text);
        foreach (var absent in new[] { "boreal", "AGENTS.md", "environment_context", "developer instructions" })
            Assert.DoesNotContain(absent, text);
    }

    [LinuxFact]
    public void TheDigestStaysUnderItsSizeLimitAndKeepsTheLatestTurns()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        var folder = Path.Combine(Home, ".claude", "projects", System.Text.RegularExpressions.Regex.Replace(project, "[^A-Za-z0-9]", "-"));
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            lines.Add(Json(new { type = "user", timestamp = Iso(-8), message = new { role = "user", content = $"Prompt {i:D2} " + new string('p', 5000) } }));
            lines.Add(Json(new { type = "assistant", timestamp = Iso(-8), message = new { role = "assistant", content = new[] { new { type = "text", text = new string('r', 6000) + $" reply end {i:D2}" } } } }));
        }
        File.WriteAllLines(Path.Combine(folder, "long.jsonl"), lines);
        var (code, text) = Digest("claude", project, Path.Combine(_root, "none.events"));
        Assert.Equal(0, code);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text!) <= Handoff.MaxBytes);
        // The latest prompt and the end of the latest reply are kept; older turns go first.
        Assert.Contains("Prompt 39", text);
        Assert.Contains("reply end 39", text);
        Assert.DoesNotContain("Prompt 00", text);
        Assert.Contains("## Repository state", text);
    }

    [LinuxFact]
    public void NoTranscriptWritesNothingAndOtherAgentsGetStatusAndGit()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        var events = Path.Combine(_root, "tab1.events");
        Events(events, new { v = 1, at = Since + 1000, kind = "status", state = "done", text = "Pushed the fix" });
        Assert.Equal((3, (string?)null), Digest("claude", project, events));
        Assert.Equal((3, (string?)null), Digest("codex", project, events));
        // A stale digest of an earlier restart never survives a failed one.
        File.WriteAllText(Path.Combine(_root, "tab1.handoff.md"), "stale");
        Assert.Equal((3, (string?)null), Digest("claude", project, events));
        var (code, text) = Digest("agy", project, events);
        Assert.Equal(0, code);
        Assert.Contains("agy, no transcript read (status channel and git only)", text);
        Assert.Contains("- done: Pushed the fix", text);
        Assert.Contains("Add the greeting page", text);
        Assert.DoesNotContain("Recent conversation", text);
        // Nothing at all to hand over: no file.
        Assert.Equal((3, (string?)null), Digest("agy", Path.Combine(_root, "empty"), Path.Combine(_root, "none.events")));
    }

    /// <summary>Runs a restart script like bs_next does, with bs_run recording the command it would start.</summary>
    private string RunRestart(string script)
    {
        var launched = Path.Combine(_root, "launched");
        File.Delete(launched);
        var r = Bash($"bs_run() {{ printf '%s\\n' \"$1\" > {Launcher.Quote(launched)}; }}\nc=$(cat {Launcher.Quote(Path.Combine(_root, "next"))}) && eval \"$c\"",
            new() { ["FIXTURE_API_KEY"] = Secret });
        File.WriteAllText(Path.Combine(_root, "next"), "");
        Assert.True(File.Exists(launched), r.Err);
        return File.ReadAllText(launched);
    }

    [LinuxFact]
    public void TheRestartSendsTheHandoverPromptOnlyWhenTheDigestCame()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        var track = session.NewTrack()!;
        var from = new TabConfig { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5", Directory = project };
        var to = new TabConfig { Name = "Atlas", Llm = "codex", Model = "gpt-6.2-sol", Directory = project };
        var plan = Handoff.For(track, from, to, Since);
        var local = Handoff.Prepare(session, track.Id);
        Assert.Equal(Path.Combine(session.Directory, "tab1.handoff.md"), local);
        File.WriteAllText(Path.Combine(_root, "next"), Launcher.RestartScript(to, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: plan));

        // No transcript: the switch's usual continuation prompt.
        var command = RunRestart(Path.Combine(_root, "next"));
        Assert.Contains(ModelSwitch.ContinuationPrompt, command);
        Assert.DoesNotContain("BoosterAI switched", command);
        Assert.False(File.Exists(local));

        // With the previous session's transcript: the prompt names the digest.
        ClaudeTranscript(project, "current", -8);
        File.WriteAllText(Path.Combine(_root, "next"), Launcher.RestartScript(to, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: plan));
        command = RunRestart(Path.Combine(_root, "next"));
        Assert.Contains($"BoosterAI switched the agent of this tab from claude · claude-opus-5-5 to codex · gpt-6.2-sol. Read {local} for what the previous agent was doing", command);
        Assert.DoesNotContain("Continue where the previous agent left off", command);
        Assert.StartsWith("codex ", command);
        Assert.Contains("Review finished", File.ReadAllText(local));
        Assert.DoesNotContain(Secret, File.ReadAllText(local));
    }

    // --- The setting's three modes: which first prompt the restart queues -------------------------------------------------

    private readonly List<int> _stopped = [];

    private (MainViewModel Vm, TabSession Session, TabViewModel Atlas) Running(string mode, bool auto = false)
    {
        var cfg = new AppConfig
        {
            QuotaWarn = false, QuotaSaveNotice = false, ContextHandoff = mode, AutoModelSwitch = auto,
            Tabs =
            [
                new() { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5", Directory = "~/atlas" },
                new() { Name = "Once", Llm = "claude", Model = "claude-opus-5-5", Command = "/report", NonInteractive = true, Directory = "~/once" },
            ],
        };
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var vm = new MainViewModel(cfg)
        {
            LimitsClock = () => now,
            QuotaNotify = (_, _) => { },
            SwitchAccounts = () =>
            [
                new("claude", "", "", null, true, true, new AccountLimits(new LimitWindow(30, now.AddHours(3), 300), new LimitWindow(100, now.AddDays(2), 10080), null, now)),
                new("codex", "", "", null, true, true, new AccountLimits(new LimitWindow(20, now.AddHours(3), 300), new LimitWindow(10, now.AddDays(2), 10080), null, now)),
            ],
            StopTabForeground = (pid, _) => { lock (_stopped) _stopped.Add(pid); },
        };
        vm.ShowNotification = (_, _, _) => { };
        var session = new TabSession(Path.Combine(_root, "sessions-" + Guid.NewGuid().ToString("N")), DateTime.Now);
        var pid = 4_100_100;
        foreach (var tab in vm.Tabs)
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack();
            tab.ShellPid = pid++;
            tab.SetState(TabState.Running, null, activity: BoosterAI.Activity.Idle);
        }
        return (vm, session, vm.Tabs.Single(t => t.Name == "Atlas"));
    }

    private static string Next(TabSession session, TabViewModel row) => File.ReadAllText(Path.Combine(session.Directory, row.TrackId! + ".next"));

    private const string HandoverPrompt = "BoosterAI switched the agent of this tab from claude · claude-opus-5-5 to codex · gpt-6.2-sol.";

    private static void ChangeToCodex(TabViewModel tab)
    {
        tab.Llm = "codex";
        tab.Model = "gpt-6.2-sol";
    }

    [Theory]
    [InlineData(Handoff.Always, null, true)]
    [InlineData(Handoff.Never, null, false)]
    [InlineData(Handoff.Ask, true, true)]
    [InlineData(Handoff.Ask, false, false)]
    // Ask with nobody answering (Restart all): it hands over.
    [InlineData(Handoff.Ask, null, true)]
    public void AManualAgentChangeHandsOverPerTheSetting(string mode, bool? answer, bool handsOver)
    {
        var (vm, session, atlas) = Running(mode);
        ChangeToCodex(atlas);
        Assert.Equal(mode == Handoff.Ask, vm.AsksHandoff(atlas));
        atlas.SendContext = answer;
        vm.RestartChanged(atlas);
        var next = Next(session, atlas);
        Assert.Equal(handsOver, next.Contains(HandoverPrompt + " Read " + atlas.Track!.Dir + "/tab1.handoff.md", StringComparison.Ordinal));
        Assert.Equal(handsOver, next.Contains(Handoff.ScriptFile, StringComparison.Ordinal));
        Assert.Equal(handsOver, File.Exists(Path.Combine(session.Directory, Handoff.ScriptFile)));
        // Without a handover (or without its digest) a manual change starts as before: no first prompt.
        Assert.DoesNotContain("Continue where the previous agent left off", next);
        Assert.Null(atlas.SendContext);
        Assert.Equal(handsOver, atlas.HandoffFile is not null);
    }

    [Fact]
    public void AModelChangeThatKeepsTheConversationNeitherAsksNorHandsOver()
    {
        var (vm, session, atlas) = Running(Handoff.Ask);
        atlas.Model = "claude-sonnet-5-5";
        Assert.False(vm.AsksHandoff(atlas));
        vm.RestartChanged(atlas);
        var next = Next(session, atlas);
        Assert.Contains("--continue", next);
        Assert.DoesNotContain(Handoff.ScriptFile, next);
        // Nor does a Run once tab, whose command a first prompt would replace.
        var once = vm.Tabs.Single(t => t.Name == "Once");
        once.Llm = "codex";
        once.Model = "gpt-6.2-sol";
        Assert.False(vm.AsksHandoff(once));
        vm.RestartChanged(once);
        Assert.DoesNotContain(Handoff.ScriptFile, Next(session, once));
    }

    [Theory]
    [InlineData(Handoff.Ask, true, true)]
    [InlineData(Handoff.Ask, false, false)]
    [InlineData(Handoff.Always, null, true)]
    [InlineData(Handoff.Never, null, false)]
    public void AQuotaSwitchHandsOverPerTheCheckboxOrTheSetting(string mode, bool? checkbox, bool handsOver)
    {
        var (vm, session, atlas) = Running(mode);
        vm.CheckQuota("claude", "", null, new AccountLimits(new LimitWindow(30, new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero), 300),
            new LimitWindow(100, new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero), 10080), null, new DateTimeOffset(2026, 11, 27, 9, 58, 0, TimeSpan.Zero)));
        Dispatcher.UIThread.RunJobs();
        var offer = Assert.Single(vm.SwitchOffers);
        // The question has the checkbox only with the setting on Ask; it starts checked.
        var question = ChoiceQuestion.Switch(offer, vm.AsksSwitchHandoff);
        Assert.Equal(mode == Handoff.Ask, question.HasCheck);
        Assert.True(question.Checked);
        Assert.Equal(SwitchResult.Switched, vm.AcceptSwitch(offer, sendContext: checkbox));
        var next = Next(session, atlas);
        Assert.Equal(handsOver, next.Contains(HandoverPrompt, StringComparison.Ordinal));
        // The continuation prompt stays the fallback when no digest comes, and the whole prompt when there is no handover.
        Assert.Contains(ModelSwitch.ContinuationPrompt, next);
    }

    [Fact]
    public void AnAutomaticSwitchHandsOverWithTheSettingOnAsk()
    {
        var (vm, session, atlas) = Running(Handoff.Ask, auto: true);
        vm.CheckQuota("claude", "", null, new AccountLimits(new LimitWindow(30, new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero), 300),
            new LimitWindow(100, new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero), 10080), null, new DateTimeOffset(2026, 11, 27, 9, 58, 0, TimeSpan.Zero)));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.SwitchOffers);
        Assert.Contains(HandoverPrompt, Next(session, atlas));
    }

    [Theory]
    [InlineData(true, "Atlas: the context from the previous agent was sent along.")]
    [InlineData(false, "Atlas: no context could be sent along from the previous agent, so the new agent started without a handover.")]
    public void TheStatusLineSaysWhetherTheContextCameAlong(bool came, string status)
    {
        var (vm, session, atlas) = Running(Handoff.Always);
        ChangeToCodex(atlas);
        vm.RestartChanged(atlas);
        Assert.NotNull(atlas.HandoffFile);
        if (came) File.WriteAllText(atlas.HandoffFile!, "# BoosterAI handover\n");
        var log = new TabLog(4_100_100, 1, true, null, false) { CliStartAt = 1_800_000_000_000 };
        Assert.Equal(RestartProgress.Started, vm.AdvanceRestart(atlas, TabState.Running, log, DateTime.UtcNow));
        Assert.Equal(status, vm.Status);
        Assert.Null(atlas.HandoffFile);
    }

    [Fact]
    public void TheSettingDefaultsToAskAndReadsUnknownValuesAsAsk()
    {
        Assert.Equal(Handoff.Ask, new AppConfig().ContextHandoff);
        Assert.Equal(Handoff.Ask, ConfigStore.Parse("""{"ContextHandoff":"sometimes"}""")!.ContextHandoff);
        Assert.Equal(Handoff.Never, ConfigStore.Parse("""{"ContextHandoff":"never"}""")!.ContextHandoff);
        var vm = new MainViewModel(new AppConfig());
        Assert.Equal(["Ask", "Always", "Never"], vm.HandoffChoices.Select(c => c.Label));
        vm.SelectedHandoff = vm.HandoffChoices.Single(c => c.Id == Handoff.Never);
        Assert.Equal(Handoff.Never, vm.ContextHandoff);
        Loc.Use("sv");
        Assert.Equal(["Fråga", "Alltid", "Aldrig"], vm.HandoffChoices.Select(c => c.Label));
    }

    [Fact]
    public void TheQuestionOffersSendAlongStartWithoutAndCancel()
    {
        var (vm, _, atlas) = Running(Handoff.Ask);
        ChangeToCodex(atlas);
        var q = ChoiceQuestion.SendContext(atlas);
        Assert.Equal(("Send along the context from the previous agent?", "Send along", "Start without", "Cancel", true),
            (q.Heading, q.Confirm, q.Alternative, q.Cancel, q.ConfirmIsDefault));
        Assert.Contains("Atlas restarts with codex · gpt-6.2-sol.", q.Body);
        Loc.Use("sv");
        q = ChoiceQuestion.SendContext(atlas);
        Assert.Equal(("Skicka med kontexten från förra agenten?", "Skicka med", "Starta utan", "Avbryt"), (q.Heading, q.Confirm, q.Alternative, q.Cancel));
    }

    [Fact]
    public void HandoffPlanIncludesOldAndNewAgentModelQuotaAndContextEstimate()
    {
        var now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var track = new TabTrack("/s/tab-lib.sh", "/s", "tab3");
        var from = new TabConfig { Llm = "claude", Model = "claude-fable-5-2", Directory = "/srv/atlas" };
        var to = new TabConfig { Llm = "codex", Model = "gpt-6-astra", Directory = "/srv/atlas", CompactTokens = 200_000 };
        var fromLimits = new AccountLimits(
            new LimitWindow(12, now.AddHours(2), 300),
            new LimitWindow(99, now.AddDays(2), 10080),
            null,
            now) { Fable = new LimitWindow(100, now.AddDays(2), 10080) };
        var toLimits = new AccountLimits(
            new LimitWindow(28, now.AddHours(4), 300),
            new LimitWindow(36, now.AddDays(4), 10080),
            new LimitCredits(true, false, "1,250"),
            now);

        var plan = Handoff.For(track, from, to, 1_796_700_000_000, new Handoff.SwitchContext(
            FromAccount: "Work",
            ToAccount: null,
            FromLimits: fromLimits,
            ToLimits: toLimits,
            ToContextTokens: 272_000,
            Now: now));

        Assert.Contains("from claude (Work) · claude-fable-5-2 to codex · gpt-6-astra", plan.Prompt);
        Assert.Contains("Previous quota: 5 h 88% left (12% used), Fable week 0% left (100% used), week 1% left (99% used)", plan.Prompt);
        Assert.Contains("New agent capacity: 5 h 72% left (28% used), week 64% left (36% used), 1,250 credits left, estimated fresh context ~272,000 tokens (auto-compact at 200,000)", plan.Prompt);
        Assert.Contains("If the previous agent paused because its quota or token budget ran out", plan.Prompt);
        Assert.DoesNotContain(';', plan.Prompt);
        Assert.DoesNotContain('"', plan.Prompt);
        Assert.DoesNotContain(';', plan.Step);
        Assert.DoesNotContain('"', plan.Step);
    }

    [Fact]
    public void HandoffPlanHandlesUnknownQuotaCleanlyWithoutFabricatingNumbers()
    {
        var now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        var from = new TabConfig { Llm = "codex", Model = Catalog.StandardModel, Directory = "/srv/atlas" };
        var to = new TabConfig { Llm = "agy", Model = Catalog.StandardModel, Directory = "/srv/atlas" };

        var plan = Handoff.For(track, from, to, null, new Handoff.SwitchContext(Now: now));

        Assert.Contains("from codex to agy", plan.Prompt);
        Assert.DoesNotContain("Previous quota:", plan.Prompt);
        Assert.DoesNotContain("New agent capacity:", plan.Prompt);
        Assert.Contains("If the previous agent paused because its quota or token budget ran out", plan.Prompt);
    }

    [LinuxFact]
    public void DigestDocumentIncludesSwitchAgentModelAndQuotaEstimate()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project();
        ClaudeTranscript(project, "quota-switch", -8);
        var events = Path.Combine(_root, "tab-q.events");
        var session = new TabSession(_root, DateTime.UtcNow);
        Handoff.Prepare(session, "tab-q");
        var track = new TabTrack(Path.Combine(session.Directory, "tab-lib.sh"), session.Directory, "tab-q");
        var now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var from = new TabConfig { Llm = "claude", Model = "claude-opus-5-5", Directory = project };
        var to = new TabConfig { Llm = "codex", Model = "gpt-6.2-sol", Directory = project };
        var plan = Handoff.For(track, from, to, Since, new Handoff.SwitchContext(
            FromAccount: "Work",
            FromLimits: new AccountLimits(new LimitWindow(100, now.AddHours(3), 300), null, null, now),
            ToLimits: new AccountLimits(new LimitWindow(15, now.AddHours(4), 300), new LimitWindow(40, now.AddDays(5), 10080), null, now),
            ToContextTokens: 400_000,
            Now: now));

        var r = Bash(plan.Step, new() { ["HOME"] = Home, ["CLAUDE_CONFIG_DIR"] = "" });
        Assert.True(r.Code == 0, r.Err);
        var text = File.ReadAllText(plan.File);
        Assert.Contains("- Previous agent and model: claude (Work) · claude-opus-5-5", text);
        Assert.Contains("- New agent and model: codex · gpt-6.2-sol", text);
        Assert.Contains("- Quota and context estimate: previous quota: 5 h 0% left (100% used) | new capacity: 5 h 85% left (15% used), week 60% left (40% used), estimated fresh context ~400,000 tokens", text);
        Assert.Contains("- Switch note: This is a fresh session on codex · gpt-6.2-sol.", text);
    }
}
