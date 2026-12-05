using System.Diagnostics;
using BoosterAI;
using Xunit;

/// <summary>
/// #378: Close all saves the context of each AI tab for the next start, and Start all offers it (Ask), uses it (Always) or
/// neither (Never). The digest itself is #375's (HandoffTests); this covers where it is kept, the save turn's step, the
/// question and the first prompt.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ResumeContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-resume").FullName;
    private readonly string _language = Loc.Language;

    public ResumeContextTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, recursive: true);
    }

    private string Store => Path.Combine(_root, "resume");

    private static TabConfig Tab(string llm = "claude", string dir = "~/atlas") =>
        new() { Id = Guid.NewGuid().ToString("N"), Name = "Atlas", Llm = llm, Model = "claude-opus-5-5", Directory = dir };

    private (string Out, string Err, int Code) Bash(string script)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        TestShell.Configure(process.StartInfo, _root);
        process.StartInfo.WorkingDirectory = _root;
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(script);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000)) throw new TimeoutException("The script did not finish.");
            return (output.Result, errors.Result, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            TestShell.StopLeftovers(_root);
        }
    }

    [Fact]
    public void OnlyInteractiveAiTabsWithASaveTurnApply()
    {
        Assert.True(ResumeContext.Applies(Tab()));
        Assert.True(ResumeContext.Applies(Tab("codex")));
        Assert.False(ResumeContext.Applies(Tab(Catalog.ShellOnly)));
        Assert.False(ResumeContext.Applies(Tab("interpreter")));
        var once = Tab();
        once.Command = "/report";
        once.NonInteractive = true;
        Assert.False(ResumeContext.Applies(once));
        var noId = Tab();
        noId.Id = "";
        Assert.False(ResumeContext.Applies(noId));
        var odd = Tab();
        odd.Id = "../x";
        Assert.False(ResumeContext.Applies(odd));
    }

    [Fact]
    public void TheSaveTurnRunsTheDigestStepBeforeItsExitAndKeepsTheTurnsExitCode()
    {
        var tab = Tab();
        var plain = Launcher.SaveAndCloseScript(tab, "tok");
        Assert.DoesNotContain("bs_save_rc", plain);
        var step = "touch " + Launcher.Quote(Path.Combine(_root, "digest"));
        var script = Launcher.SaveAndCloseScript(tab, "tok", step);
        Assert.DoesNotContain(';', script);
        Assert.Contains("bs_ev close-save token='tok'", script);
        if (OperatingSystem.IsWindows()) return;
        // bs_next evals the queued file: the save turn fails with 3, the step still runs, then cli-exit names the turn's code.
        var log = Path.Combine(_root, "log");
        var stubs = $"bs_cli() {{ :\n}}\nbs_ev() {{ :\n}}\nbs_stream() {{ return 3\n}}\nbs_done() {{ [ -e {Launcher.Quote(Path.Combine(_root, "digest"))} ] && echo \"digest rc=$1\" > {Launcher.Quote(log)}\n}}\n";
        var withDir = Launcher.SaveAndCloseScript(Tab(dir: _root), "tok", step);
        var r = Bash(stubs + $"c={Launcher.Quote(withDir)}\neval \"$c\"");
        Assert.True(File.Exists(log), r.Err);
        Assert.Equal("digest rc=3", File.ReadAllText(log).Trim());
    }

    [Fact]
    public void PrepareRecordsTheTabAndFindOffersTheDigestOnlyForTheSameDirectoryAndRecently()
    {
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        var track = session.NewTrack()!;
        var tab = Tab();
        var plan = ResumeContext.Prepare(session, track, tab, 1_800_000_000_000, Store);
        Assert.NotNull(plan);
        Assert.Equal(Path.Combine(Store, tab.Id + ".handoff.md"), plan!.LocalFile);
        Assert.True(File.Exists(Path.Combine(session.Directory, Handoff.ScriptFile)));
        // The step writes the digest in close mode, for the tab as launched (its directory, events and transcript hint).
        Assert.Contains(" close >/dev/null", plan.Step);
        Assert.Contains("1800000000000", plan.Step);
        Assert.Contains(track.Id + ".events", plan.Step);
        Assert.DoesNotContain(';', plan.Step);

        var now = DateTime.UtcNow;
        // Nothing written (no transcript, the step failed): nothing to offer.
        Assert.Null(ResumeContext.Find(tab, "Atlas", now, Store));
        Assert.False(ResumeContext.Saved(plan));
        File.WriteAllText(plan.LocalFile, "# BoosterAI handover\n");
        Assert.True(ResumeContext.Saved(plan));
        var found = ResumeContext.Find(tab, " Atlas ", now, Store);
        Assert.NotNull(found);
        Assert.Equal(("claude · claude-opus-5-5", tab.Id), (found!.Label, found.TabId));
        Assert.StartsWith("Atlas: claude · claude-opus-5-5, saved ", found.Line);

        // Another directory (the project moved) or an old digest is not offered; another agent is (it reads what the previous did).
        var moved = ConfigStore.Copy(new AppConfig { Tabs = [tab] }).Tabs[0];
        moved.Directory = "~/elsewhere";
        Assert.Null(ResumeContext.Find(moved, "Atlas", now, Store));
        var codex = ConfigStore.Copy(new AppConfig { Tabs = [tab] }).Tabs[0];
        codex.Llm = "codex";
        Assert.NotNull(ResumeContext.Find(codex, "Atlas", now, Store));
        Assert.Null(ResumeContext.Find(tab, "Atlas", now + ResumeContext.MaxAge + TimeSpan.FromMinutes(1), Store));

        // The next Close all replaces it: Prepare removes the earlier digest first.
        Assert.NotNull(ResumeContext.Prepare(session, track, tab, null, Store));
        Assert.False(File.Exists(plan.LocalFile));
        File.WriteAllText(plan.LocalFile, "# BoosterAI handover\n");
        ResumeContext.Discard(tab.Id, Store);
        Assert.Empty(Directory.GetFiles(Store));
    }

    [Fact]
    public void ThePromptNamesTheDigestAndCarriesNoCharactersATabCommandCannotHold()
    {
        var c = new ResumeCandidate("id", "Atlas", "claude · claude-opus-5-5", new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc), "/home/me/.local/resume/id.handoff.md");
        var prompt = ResumeContext.Prompt(c);
        Assert.StartsWith("BoosterAI closed this tab with Close all (claude · claude-opus-5-5, 2026-12-04 ", prompt);
        Assert.Contains("Read /home/me/.local/resume/id.handoff.md for what the agent was doing", prompt);
        Assert.Contains("continue where it left off.", prompt);
        Assert.DoesNotContain(';', prompt);
        Assert.DoesNotContain('"', prompt);
        // A tab started with it gets it as its first prompt; a launch prompt wins over it.
        var tab = Tab();
        tab.Prompt = prompt;
        Assert.Contains("BoosterAI closed this tab", Launcher.TabScript(tab, track: new TabTrack("/s/lib.sh", "/s", "tab1")));
        Assert.Contains("BoosterAI closed this tab", Launcher.TabScript(Launcher.InWsl(tab)));
        Assert.DoesNotContain("BoosterAI closed this tab", Launcher.TabScript(tab, "Other prompt"));
        // Never saved in the config.
        Assert.DoesNotContain("BoosterAI closed", System.Text.Json.JsonSerializer.Serialize(new AppConfig { Tabs = [tab] }, ConfigJsonContext.Default.AppConfig));
    }

    [LinuxFact]
    public void TheDigestSaysCloseAllSavedIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(_root, Handoff.ScriptFile);
        File.WriteAllText(script, Handoff.Script);
        var events = Path.Combine(_root, "tab1.events");
        File.WriteAllText(events, "{\"v\":1,\"at\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ",\"kind\":\"status\",\"state\":\"done\",\"text\":\"Pushed the fix\"}\n");
        var output = Path.Combine(_root, "out.md");
        var r = Bash($"python3 {Launcher.Quote(script)} {Launcher.Quote(output)} agy '' {Launcher.Quote(_root)} 0 {Launcher.Quote(events)} '' 'agy' '' close");
        Assert.True(r.Code == 0, r.Err);
        var text = File.ReadAllText(output);
        Assert.Contains("BoosterAI closed this tab with Close all (", text);
        Assert.Contains("after its agent (agy) saved its work", text);
        Assert.DoesNotContain("switched the agent", text);
        Assert.Contains("- done: Pushed the fix", text);
    }

    // --- Start all --------------------------------------------------------------------------------------------------------

    private static (MainViewModel Vm, TabConfig Atlas, TabConfig Boreal) Stopped(string mode, string prefix)
    {
        var atlas = new TabConfig { Id = Guid.NewGuid().ToString("N"), Name = prefix + "Atlas", Llm = "claude", Model = "claude-opus-5-5", Directory = "~/atlas" };
        var boreal = new TabConfig { Id = Guid.NewGuid().ToString("N"), Name = prefix + "Boreal", Llm = "codex", Directory = "~/boreal" };
        var vm = new MainViewModel(new AppConfig { ContextHandoff = mode, QuotaWarn = false, Tabs = [atlas, boreal] });
        vm.ShowNotification = (_, _, _) => { };
        return (vm, atlas, boreal);
    }

    /// <summary>Saves a digest for the tab as Close all would.</summary>
    private static string Saved(TabConfig tab)
    {
        var session = new TabSession(TabSession.DefaultRoot, DateTime.Now);
        var plan = ResumeContext.Prepare(session, session.NewTrack()!, tab, null)!;
        File.WriteAllText(plan.LocalFile, "# BoosterAI handover\n");
        return plan.LocalFile;
    }

    private static string? StartPrompt(string name) =>
        TestTerminal.For(name).Last().Tabs.Single(t => t.Name == name).Prompt;

    [Theory]
    [InlineData(Handoff.Ask, true, true)]
    [InlineData(Handoff.Ask, false, false)]
    [InlineData(Handoff.Ask, null, true)]
    [InlineData(Handoff.Always, null, true)]
    [InlineData(Handoff.Never, null, false)]
    public void StartAllUsesTheSavedContextPerTheAnswerOrTheSettingAndOnlyOnce(string mode, bool? answer, bool used)
    {
        var prefix = "r" + Guid.NewGuid().ToString("N")[..6] + "-";
        var (vm, atlas, boreal) = Stopped(mode, prefix);
        var file = Saved(atlas);
        Assert.Equal(mode == Handoff.Ask, vm.AsksResume);
        Assert.Equal(mode == Handoff.Never ? 0 : 1, vm.ResumeCandidates().Count);
        Assert.True(vm.Launch(answer));
        if (used) AssertLaunchedWithReadableContext(vm.Tabs[0], "# BoosterAI handover\n");
        else Assert.Null(StartPrompt(prefix + "Atlas"));
        Assert.Null(StartPrompt(prefix + "Boreal"));
        Assert.Equal(used ? $"Started with the context from last time: {prefix}Atlas." : "", vm.Status);
        // Used or declined, it is gone: the next start never offers it again.
        Assert.False(File.Exists(file));
        Assert.Empty(vm.ResumeCandidates());
        Assert.False(vm.AsksResume);
    }

    [Fact]
    public void AFailedTerminalLaunchLeavesTheOriginalContextAvailableForRetry()
    {
        var (vm, atlas, _) = Stopped(Handoff.Always, TestTerminal.FailPrefix + Guid.NewGuid().ToString("N"));
        var file = Saved(atlas);
        const string context = "# BoosterAI handover\n\nKeep these saved notes.\n";
        File.WriteAllText(file, context);

        Assert.False(vm.Launch());
        Assert.Equal(context, File.ReadAllText(file));
        Assert.Single(vm.ResumeCandidates());

        var row = vm.Tabs[0];
        row.Name = "retry-" + Guid.NewGuid().ToString("N");
        vm.Tabs[1].Name = "retry-" + Guid.NewGuid().ToString("N");
        Assert.True(vm.Launch());
        Assert.False(File.Exists(file));
        AssertLaunchedWithReadableContext(row, context);
    }

    private static void AssertLaunchedWithReadableContext(TabViewModel row, string context)
    {
        var prompt = Assert.IsType<string>(StartPrompt(row.Name));
        var track = Assert.IsType<TabTrack>(row.Track);
        var read = $"Read {track.Dir}/";
        Assert.Contains(read, prompt);
        var nameStart = prompt.IndexOf(read, StringComparison.Ordinal) + read.Length;
        var nameEnd = prompt.IndexOf(" for what", nameStart, StringComparison.Ordinal);
        var local = Path.Combine(row.Session!.Directory, prompt[nameStart..nameEnd]);
        Assert.Equal(context, File.ReadAllText(local));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(local));
    }

    [Fact]
    public void TheQuestionNamesTheTabsWithContextAndThoseWithout()
    {
        var prefix = "q" + Guid.NewGuid().ToString("N")[..6] + "-";
        var (vm, atlas, _) = Stopped(Handoff.Ask, prefix);
        Saved(atlas);
        var q = vm.ResumeQuestion();
        Assert.Equal(("Start with the context from last time?", "Start with context", "Start without", "Cancel", true),
            (q.Heading, q.Confirm, q.Alternative, q.Cancel, q.ConfirmIsDefault));
        Assert.Contains($"• {prefix}Atlas: claude · claude-opus-5-5, saved ", q.Body);
        Assert.Contains($"Without saved context: {prefix}Boreal.", q.Body);
        Loc.Use("sv");
        q = vm.ResumeQuestion();
        Assert.Equal(("Starta med kontexten från förra gången?", "Starta med kontext", "Starta utan", "Avbryt"), (q.Heading, q.Confirm, q.Alternative, q.Cancel));
        Assert.Contains($"• {prefix}Atlas: claude · claude-opus-5-5, sparad ", q.Body);
        Assert.Contains($"Utan sparad kontext: {prefix}Boreal.", q.Body);
    }

    [Theory]
    [InlineData(Handoff.Ask, true)]
    [InlineData(Handoff.Always, true)]
    [InlineData(Handoff.Never, false)]
    public void CloseAllSaysItSavesTheContextUnlessTheSettingIsNever(string mode, bool says)
    {
        var (vm, _, _) = Stopped(mode, "c-");
        var close = vm.PrepareCloseAll();
        Assert.Equal(says, close.Message.Contains("saves a short digest of each agent's context", StringComparison.Ordinal));
        var row = new ClosingTab(vm.Tabs[0]) { ContextSaved = true };
        row.Phase = ClosePhase.Closed;
        Assert.Equal("Closed · context saved", row.Text);
        row.ContextSaved = false;
        Assert.Equal("Closed", row.Text);
    }
}
