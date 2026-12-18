using System.Diagnostics;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #609: Interactive tabs with /orkester enabled keep the orchestra start command (including CommandArgs and Codex's
/// $orkester skill check) when starting or restarting with context handover or saved context.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class OrkesterHandoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-orkester-handover").FullName;
    private readonly string _language = Loc.Language;

    public OrkesterHandoverTests()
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

    private static TabTrack Track(string dir = "/s", string id = "tab1") => new(dir + "/tab-lib.sh", dir, id);

    private (string Out, string Err, int Code) Bash(string script)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = _root,
            }
        };
        TestShell.Configure(process.StartInfo, _root);
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(script);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) throw new TimeoutException("The bash test did not finish.");
            return (output.Result, errors.Result, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            TestShell.StopLeftovers(_root);
        }
    }

    private (string Out, string Err, int Code) BashSyntaxCheck(string script)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("bash")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = _root,
            }
        };
        TestShell.Configure(process.StartInfo, _root);
        process.StartInfo.ArgumentList.Add("-n");
        try
        {
            process.Start();
            process.StandardInput.Write(script);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000)) throw new TimeoutException("bash -n timed out.");
            return (output.Result, errors.Result, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("aider")]
    [InlineData("openhands")]
    [InlineData("interpreter")]
    public void AgentSwitchWithHandoffAndContinuationIncludesOrkesterOnlyWhenEnabled(string llm)
    {
        var track = Track();
        var from = new TabConfig { Name = "Atlas", Llm = llm == "claude" ? "codex" : "claude", Directory = "~/atlas", Orkester = true };
        var withOrkester = new TabConfig { Name = "Atlas", Llm = llm, Directory = "~/atlas", Orkester = true, CommandArgs = "#609" };
        var withoutOrkester = new TabConfig { Name = "Atlas", Llm = llm, Directory = "~/atlas", Orkester = false, Command = "/deploy", CommandArgs = "#609" };

        var planOn = Handoff.For(track, from, withOrkester, null);
        var planOff = Handoff.For(track, from, withoutOrkester, null);

        var scriptOn = Launcher.RestartScript(withOrkester, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: planOn);
        var scriptOff = Launcher.RestartScript(withoutOrkester, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: planOff);
        var fallbackOnlyOn = Launcher.RestartScript(withOrkester, track, resume: false, ModelSwitch.ContinuationPrompt);
        var fallbackOnlyOff = Launcher.RestartScript(withoutOrkester, track, resume: false, ModelSwitch.ContinuationPrompt);

        foreach (var s in new[] { scriptOn, scriptOff, fallbackOnlyOn, fallbackOnlyOff })
        {
            Assert.DoesNotContain(';', s);
            Assert.DoesNotContain('"', s);
        }

        // Orkester: true includes both the orchestra command/instruction (with CommandArgs) and the handover/continuation prompt.
        Assert.Contains(planOn.Prompt, scriptOn);
        Assert.Contains(ModelSwitch.ContinuationPrompt, scriptOn);
        Assert.Contains(ModelSwitch.ContinuationPrompt, fallbackOnlyOn);
        if (llm == "claude")
        {
            Assert.Contains("/orkester #609 " + planOn.Prompt, scriptOn);
            Assert.Contains("/orkester #609 " + ModelSwitch.ContinuationPrompt, scriptOn);
            Assert.Contains("/orkester #609 " + ModelSwitch.ContinuationPrompt, fallbackOnlyOn);
        }
        else if (llm == "codex")
        {
            Assert.Contains(".agents/skills/orkester", scriptOn);
            Assert.Contains(" #609 " + planOn.Prompt, scriptOn);
            Assert.Contains(" #609 " + ModelSwitch.ContinuationPrompt, scriptOn);
            Assert.Contains(".agents/skills/orkester", fallbackOnlyOn);
            Assert.Contains(" #609 " + ModelSwitch.ContinuationPrompt, fallbackOnlyOn);
        }
        else
        {
            // RestartScript wraps the CLI command inside bs_run '...' (single-quoted twice), so compare the prefix up to the apostrophe
            // plus the scope/files tail and the exact handover/continuation prompt.
            Assert.Contains("Start the orchestra", scriptOn);
            Assert.Contains("for the scope: #609.", scriptOn);
            Assert.Contains(".claude/commands/orkester.md. " + planOn.Prompt, scriptOn);
            Assert.Contains(".claude/commands/orkester.md. " + ModelSwitch.ContinuationPrompt, scriptOn);
            Assert.Contains("Start the orchestra", fallbackOnlyOn);
            Assert.Contains("for the scope: #609.", fallbackOnlyOn);
            Assert.Contains(".claude/commands/orkester.md. " + ModelSwitch.ContinuationPrompt, fallbackOnlyOn);
        }

        // Orkester: false never includes /orkester, $orkester, orchestra instruction, or custom Command.
        foreach (var s in new[] { scriptOff, fallbackOnlyOff })
        {
            Assert.DoesNotContain("/orkester", s);
            Assert.DoesNotContain("$orkester", s);
            Assert.DoesNotContain("Start the orchestra", s);
            Assert.DoesNotContain("/deploy", s);
        }
        Assert.Contains(planOff.Prompt, scriptOff);
        Assert.Contains(ModelSwitch.ContinuationPrompt, scriptOff);
        Assert.Contains(ModelSwitch.ContinuationPrompt, fallbackOnlyOff);
    }

    [Theory]
    [InlineData("claude", false)]
    [InlineData("codex", false)]
    [InlineData("agy", false)]
    [InlineData("aider", false)]
    [InlineData("openhands", false)]
    [InlineData("interpreter", false)]
    [InlineData("claude", true)]
    [InlineData("codex", true)]
    [InlineData("agy", true)]
    [InlineData("aider", true)]
    [InlineData("openhands", true)]
    [InlineData("interpreter", true)]
    public void SavedContextFromCloseAllAndWslMaintenanceIncludesOrkesterInTrackedAndFallbackBranches(string llm, bool maintenance)
    {
        var candidate = new ResumeCandidate("tab1", "Atlas", "claude · claude-opus-5-5",
            new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc), "/s/tab1.resume.md") { Maintenance = maintenance };
        var resumePrompt = ResumeContext.Prompt(candidate);
        var tabOn = new TabConfig { Name = "Atlas", Llm = llm, Directory = "~/atlas", Orkester = true, CommandArgs = "scope-a", Prompt = resumePrompt };
        var tabOff = new TabConfig { Name = "Atlas", Llm = llm, Directory = "~/atlas", Orkester = false, Command = "/deploy", CommandArgs = "scope-a", Prompt = resumePrompt };
        var track = Track();

        var trackedOn = Launcher.TabScript(tabOn, track: track);
        var plainOn = Launcher.TabScript(tabOn);
        var trackedOff = Launcher.TabScript(tabOff, track: track);
        var plainOff = Launcher.TabScript(tabOff);

        foreach (var s in new[] { trackedOn, plainOn, trackedOff, plainOff })
        {
            Assert.DoesNotContain(';', s);
            Assert.DoesNotContain('"', s);
        }

        // Both the tracked ("then") and untracked fallback ("else") branches must include the orchestra start command.
        var elseSplit = trackedOn.Split("\nelse ");
        Assert.Equal(2, elseSplit.Length);
        foreach (var branch in elseSplit)
        {
            Assert.Contains(resumePrompt, branch);
            if (llm == "claude") Assert.Contains("/orkester scope-a " + resumePrompt, branch);
            else if (llm == "codex") Assert.Contains(".agents/skills/orkester", branch);
            else Assert.Contains("Start the orchestra", branch);
        }

        // Orkester: false never adds /orkester or custom /deploy.
        foreach (var s in new[] { trackedOff, plainOff })
        {
            Assert.Contains(resumePrompt, s);
            Assert.DoesNotContain("/orkester", s);
            Assert.DoesNotContain("$orkester", s);
            Assert.DoesNotContain("Start the orchestra", s);
            Assert.DoesNotContain("/deploy", s);
        }

        // An explicit override prompt (such as InstallOrkesterPrompt) must still replace the start command without prepending /orkester.
        var install = Launcher.TabScript(tabOn, Launcher.InstallOrkesterPrompt, track);
        Assert.Contains(Launcher.InstallOrkesterPrompt, install);
        Assert.DoesNotContain("/orkester scope-a", install);
        Assert.DoesNotContain("Start the orchestra", install);
    }

    [Fact]
    public void SpecialCharactersInCommandArgsAreSafelyQuotedInWindowsTerminalAndRestartScripts()
    {
        var track = Track("/s", "tab1");
        var resume = ResumeContext.Prompt(new ResumeCandidate("id1", "Atlas", "claude", new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc), "/s/tab1.resume.md"));
        var from = new TabConfig { Name = "Atlas", Llm = "claude", Directory = "/srv/\"quoted\" dir", Orkester = true };
        foreach (var llm in new[] { "claude", "codex", "agy", "aider", "openhands", "interpreter" })
        {
            var tab = new TabConfig
            {
                Name = "Atlas \"1\"",
                Llm = llm,
                Directory = "/srv/\"quoted\" dir",
                Orkester = true,
                CommandArgs = "a; b \"c\" 'd'\ne",
                Prompt = resume,
            };
            var wtArgs = Launcher.WindowsTerminalArgs([tab], "Ubuntu", null, [track], "BoosterAI-test", 100);
            Assert.All(wtArgs, a => Assert.DoesNotContain('"', a));
            // Only the explicit Windows Terminal command separator argument ";" before focus-tab may contain ';'.
            Assert.All(wtArgs.Where(a => a != ";"), a => Assert.DoesNotContain(';', a));

            var plan = Handoff.For(track, from, tab, null);
            var restart = Launcher.RestartScript(tab, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: plan);
            Assert.DoesNotContain(';', restart);
            Assert.DoesNotContain('"', restart);
        }
    }

    [LinuxFact]
    public void GeneratedScriptsPassBashSyntaxCheckAndDeliverExactArgumentsInBash()
    {
        if (!OperatingSystem.IsLinux()) return;
        var project = Path.Combine(_root, "proj");
        Directory.CreateDirectory(project);
        var track = Track(_root, "tab1");
        var resume = ResumeContext.Prompt(new ResumeCandidate("id1", "Atlas", "claude",
            new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc), Path.Combine(_root, "tab1.resume.md")));
        var args = "issue #609; \"quoted\" 'it's'";

        // 1. Verify bash -n syntax check for every CLI on both TabScript and RestartScript.
        var from = new TabConfig { Name = "Atlas", Llm = "claude", Directory = project, Orkester = true };
        foreach (var llm in new[] { "claude", "codex", "agy", "aider", "openhands", "interpreter" })
        {
            var tab = new TabConfig { Name = "Atlas", Llm = llm, Directory = project, Orkester = true, CommandArgs = args, Prompt = resume };
            var plan = Handoff.For(track, from, tab, null);
            foreach (var script in new[]
            {
                Launcher.TabScript(tab),
                Launcher.TabScript(tab, track: track),
                Launcher.RestartScript(tab, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: plan),
                Launcher.RestartScript(tab, track, resume: false, ModelSwitch.ContinuationPrompt),
            })
            {
                var check = BashSyntaxCheck(script);
                Assert.True(check.Code == 0, $"{llm} bash -n failed: {check.Err}\nScript:\n{script}");
            }
        }

        // Helper that executes an untracked TabScript with a stubbed CLI and returns its argv lines.
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(binDir);
        string[] RunTab(TabConfig tab)
        {
            var outFile = Path.Combine(_root, "argv-" + Guid.NewGuid().ToString("N"));
            string prefix;
            if (tab.Llm == "interpreter")
            {
                // InterpreterCli probes with `command timeout ... interpreter --help`, which requires an executable on PATH.
                var stub = Path.Combine(binDir, "interpreter");
                File.WriteAllText(stub, $"#!/usr/bin/env bash\nif [ \"$1\" = --help ]; then printf '%s\\n' '--oss'; exit 0; fi\nprintf '%s\\n' \"$@\" > {Launcher.Quote(outFile)}\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                prefix = $"export PATH={Launcher.Quote(binDir)}:\"$PATH\"\n";
            }
            else
            {
                prefix = $"{tab.Llm}() {{ printf '%s\\n' \"$@\" > {Launcher.Quote(outFile)}; }}\n";
            }
            // Replace trailing "exec bash" so bash exits after running the stub CLI.
            var script = Launcher.TabScript(tab).Replace(" || true && exec bash", "");
            var r = Bash(prefix + script);
            Assert.True(r.Code == 0, r.Err);
            return File.ReadAllLines(outFile);
        }

        // 2. Claude: starts with /orkester + CommandArgs + resume prompt, special chars preserved verbatim.
        var claudeArgs = RunTab(new TabConfig { Llm = "claude", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["--model", "default", "/orkester " + args + " " + resume], claudeArgs);

        // 3. Codex without .agents/skills/orkester -> falls back to /orkester.
        var codexFallback = RunTab(new TabConfig { Llm = "codex", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["-c", "tui.auto_recap=false", "/orkester " + args + " " + resume], codexFallback);

        // 4. Codex WITH .agents/skills/orkester -> uses $orkester.
        Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", "orkester"));
        var codexSkill = RunTab(new TabConfig { Llm = "codex", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["-c", "tui.auto_recap=false", "$orkester " + args + " " + resume], codexSkill);

        // 5. Codex via RestartScript (bs_run eval) with handoff file present vs absent.
        var codexTab = new TabConfig { Llm = "codex", Directory = project, Orkester = true, CommandArgs = "#609" };
        var planCodex = Handoff.For(track, from, codexTab, null);
        var codexRestartOut = Path.Combine(_root, "codex-restart");
        var restartScript = Launcher.RestartScript(codexTab, track, resume: false, ModelSwitch.ContinuationPrompt, handoff: planCodex);
        var bsStubs = $"codex() {{ printf '%s\\n' \"$@\" > {Launcher.Quote(codexRestartOut)}; }}\n"
            + "bs_run() { eval \"$1\"; }\n";
        // No handoff file -> else branch runs continuation prompt with $orkester #609.
        File.Delete(planCodex.File);
        var r1 = Bash(bsStubs + restartScript);
        Assert.True(r1.Code == 0, r1.Err);
        Assert.Equal(["-c", "tui.auto_recap=false", "$orkester #609 " + ModelSwitch.ContinuationPrompt], File.ReadAllLines(codexRestartOut));

        // Handoff file exists -> then branch runs handover prompt with $orkester #609.
        File.WriteAllText(planCodex.File, "# BoosterAI handover\n");
        // Skip handoff.py step in stubbed test by running the if-branch directly via RestartScript with an empty-transcript-safe file:
        var r2 = Bash(bsStubs + $"cd {Launcher.Quote(project)} && if [ -s {Launcher.Quote(planCodex.File)} ]\nthen "
            + restartScript[(restartScript.IndexOf("\nthen ", StringComparison.Ordinal) + 6)..restartScript.IndexOf("\nelse ", StringComparison.Ordinal)]
            + "\nfi");
        Assert.True(r2.Code == 0, r2.Err);
        Assert.Equal(["-c", "tui.auto_recap=false", "$orkester #609 " + planCodex.Prompt], File.ReadAllLines(codexRestartOut));

        // 6. AGY, Aider, OpenHands, Open Interpreter get OrkesterInstruction(args) + " " + resume.
        var expectedInstruction = StartCommands.OrkesterInstruction(args) + " " + resume;
        var agyArgs = RunTab(new TabConfig { Llm = "agy", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["-i", expectedInstruction, "--add-dir", project], agyArgs);

        var aiderArgs = RunTab(new TabConfig { Llm = "aider", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["-m", expectedInstruction], aiderArgs);

        var openHandsArgs = RunTab(new TabConfig { Llm = "openhands", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal(["--task", expectedInstruction], openHandsArgs);

        var interpArgs = RunTab(new TabConfig { Llm = "interpreter", Directory = project, Orkester = true, CommandArgs = args, Prompt = resume });
        Assert.Equal([expectedInstruction], interpArgs);

        // 7. Orkester: false passes only the resume prompt.
        var claudeOff = RunTab(new TabConfig { Llm = "claude", Directory = project, Orkester = false, CommandArgs = args, Prompt = resume });
        Assert.Equal(["--model", "default", resume], claudeOff);
    }

    [Fact]
    public void QuotaSwitchAndManualSwitchOnOrkesterTabQueueOrkesterWithHandover()
    {
        var project = Path.Combine(_root, "orkester-proj");
        Directory.CreateDirectory(Path.Combine(project, ".claude", "commands"));
        File.WriteAllText(Path.Combine(project, ".claude", "commands", "orkester.md"), "# orkester\n");

        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
        var cfg = new AppConfig
        {
            QuotaWarn = false,
            QuotaSaveNotice = false,
            ContextHandoff = Handoff.Always,
            Tabs = [new() { Name = "Atlas", Llm = "claude", Model = "claude-opus-5-5", Directory = project, Orkester = true, CommandArgs = "backend" }],
        };
        var vm = new MainViewModel(cfg)
        {
            LimitsClock = () => now,
            QuotaNotify = (_, _) => { },
            SwitchAccounts = () =>
            [
                new("claude", "", "", null, true, true, new AccountLimits(new LimitWindow(30, now.AddHours(3), 300), new LimitWindow(100, now.AddDays(2), 10080), null, now)),
                new("codex", "", "", null, true, true, new AccountLimits(new LimitWindow(10, now.AddHours(3), 300), new LimitWindow(15, now.AddDays(2), 10080), null, now)),
            ],
            StopTabForeground = (_, _) => { },
        };
        vm.ShowNotification = (_, _, _) => { };
        var session = new TabSession(Path.Combine(_root, "sessions-" + Guid.NewGuid().ToString("N")), DateTime.Now);
        var atlas = vm.Tabs[0];
        atlas.HasOrkester = true;
        atlas.LaunchedAs = atlas.ToConfig(forLaunch: true);
        atlas.Session = session;
        atlas.Track = session.NewTrack();
        atlas.ShellPid = 4_200_100;
        atlas.SetState(TabState.Running, null, activity: Activity.Idle);

        vm.CheckQuota("claude", "", null, new AccountLimits(
            new LimitWindow(30, now.AddHours(3), 300),
            new LimitWindow(100, now.AddDays(2), 10080),
            null, now));
        Dispatcher.UIThread.RunJobs();
        var offer = Assert.Single(vm.SwitchOffers);
        Assert.Equal(SwitchResult.Switched, vm.AcceptSwitch(offer));

        var next = File.ReadAllText(Path.Combine(session.Directory, atlas.Track!.Id + ".next"));
        Assert.Contains(".agents/skills/orkester", next);
        Assert.Contains(" backend BoosterAI switched the agent of this tab from claude · claude-opus-5-5 to codex · gpt-6.2-sol.", next);
        Assert.Contains(" backend " + ModelSwitch.ContinuationPrompt, next);
        Assert.DoesNotContain(';', next);
        Assert.DoesNotContain('"', next);
    }

    [Fact]
    public void OrchestraReloadDoesNotDoubleFireOnContextHandoverStart()
    {
        var tab = new TabConfig { Name = "Atlas", Llm = "claude", Directory = "~/atlas", Orkester = true, NonInteractive = false };
        var track = Track();
        var resume = ResumeContext.Prompt(new ResumeCandidate("id1", "Atlas", "claude",
            new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc), "/s/tab1.resume.md"));
        tab.Prompt = resume;

        // Claude interactive orchestra tab keeps bs_run ... input for future manual reloads.
        Assert.Equal(" input", Launcher.PtyMode(tab, track, Launcher.IsOneShot(tab, resume, false)));
        Assert.Contains("/orkester " + resume, Launcher.TabScript(tab, track: track));

        // During startup (before any turn completes, after SessionStart ready without IdleAt, or while busy executing the handover /orkester turn),
        // OrchestraReload.Due is null and never auto-sends a second /orkester.
        var now = DateTime.UtcNow;
        var startedMs = DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeMilliseconds();
        var startupLog = TabLog.Parse($"{startedMs} cli-start\n{startedMs + 10} input-ready protocol=2\n{startedMs + 20} ready\n");
        var busyLog = TabLog.Parse($"{startedMs} cli-start\n{startedMs + 10} input-ready protocol=2\n{startedMs + 20} busy\n");

        Assert.Null(OrchestraReload.Due(tab, TabState.Running, Activity.Idle, false, false, startupLog, now.AddSeconds(-5), null, now));
        Assert.Null(OrchestraReload.Due(tab, TabState.Running, Activity.Busy, false, false, busyLog, now.AddSeconds(-5), null, now));
    }

    [Fact]
    public void StartAllWithSavedContextPreservesOrkesterInGeneratedLaunchScript()
    {
        var project = Path.Combine(_root, "resume-orkester-proj");
        Directory.CreateDirectory(Path.Combine(project, ".claude", "commands"));
        File.WriteAllText(Path.Combine(project, ".claude", "commands", "orkester.md"), "# orkester\n");

        var prefix = "ro" + Guid.NewGuid().ToString("N")[..6] + "-";
        var tabOn = new TabConfig { Id = Guid.NewGuid().ToString("N"), Name = prefix + "On", Llm = "claude", Directory = project, Orkester = true, CommandArgs = "ui" };
        var tabOff = new TabConfig { Id = Guid.NewGuid().ToString("N"), Name = prefix + "Off", Llm = "claude", Directory = project, Orkester = false };
        var vm = new MainViewModel(new AppConfig { ContextHandoff = Handoff.Always, QuotaWarn = false, Tabs = [tabOn, tabOff] });
        vm.ShowNotification = (_, _, _) => { };
        foreach (var row in vm.Tabs) row.HasOrkester = true;

        var prepSession = new TabSession(TabSession.DefaultRoot, DateTime.Now);
        foreach (var t in new[] { tabOn, tabOff })
        {
            var plan = ResumeContext.Prepare(prepSession, prepSession.NewTrack()!, t, null)!;
            File.WriteAllText(plan.LocalFile, "# BoosterAI handover\n");
        }

        Assert.True(vm.Launch());
        var req = TestTerminal.For(prefix + "On").Last();
        var launchedOn = req.Tabs.Single(t => t.Name == prefix + "On");
        var launchedOff = req.Tabs.Single(t => t.Name == prefix + "Off");
        Assert.True(launchedOn.Orkester);
        Assert.NotNull(launchedOn.Prompt);
        Assert.False(launchedOff.Orkester);
        Assert.NotNull(launchedOff.Prompt);

        var scriptOn = Launcher.TabScript(launchedOn, req.Prompt, req.Tracks[0], req.Resume);
        var scriptOff = Launcher.TabScript(launchedOff, req.Prompt, req.Tracks[1], req.Resume);
        Assert.Contains("/orkester ui " + launchedOn.Prompt, scriptOn);
        Assert.DoesNotContain("/orkester", scriptOff);
        Assert.Contains(launchedOff.Prompt!, scriptOff);
        Assert.DoesNotContain(';', scriptOn);
        Assert.DoesNotContain('"', scriptOn);
    }
}
