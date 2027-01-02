using System.Diagnostics;
using BoosterAI;
using Xunit;

public class LauncherTests
{
    [Fact]
    public void ClaudeWithModelAndOrkester() => Assert.Equal(
        "cd ~/'proj' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model 'claude-opus-5-5' '/orkester' || true && exec bash",
        Launcher.TabScript(new TabConfig { Directory = "~/proj", Llm = "claude", Model = "claude-opus-5-5", Orkester = true }));

    [Fact]
    public void ShellOnlyQuotesApostrophes() => Assert.Equal(
        @"cd '/srv/it'\''s' || true && exec bash",
        Launcher.TabScript(new TabConfig { Directory = "/srv/it's", Llm = Catalog.ShellOnly }));

    [Fact]
    public void ScriptsNeverContainSemicolons()
    {
        foreach (var llm in Catalog.Llms)
            Assert.DoesNotContain(';', Launcher.TabScript(new TabConfig { Llm = llm, Orkester = true, Model = "x" }));
    }

    [Fact]
    public void InstallPromptSurvivesWindowsTerminal()
    {
        Assert.DoesNotContain(';', Launcher.InstallOrkesterPrompt);
        Assert.Contains("-i '", Launcher.TabScript(new TabConfig { Llm = "agy" }, "hej"));
        Assert.EndsWith("claude --model default 'hej' || true && exec bash", Launcher.TabScript(new TabConfig { Llm = "claude", Orkester = true }, "hej"));
    }

    private static TabConfig Once(string llm, bool orkester = true, string model = "x") =>
        new() { Directory = "~/proj", Llm = llm, Model = model, Orkester = orkester, NonInteractive = true };

    /// <summary>
    /// Windows Terminal wraps a new-tab argument in "…" without escaping embedded double quotes; wsl.exe then drops
    /// them and splits the rest on whitespace, so a tab command with a raw '"' never starts its CLI (#124).
    /// </summary>
    [Fact]
    public void WindowsTerminalArgumentsHaveNoDoubleQuotes()
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1", true, true);
        var tabs = new List<TabConfig>
        {
            new() { Name = "Say \"hi\"", Directory = "/srv/\"quoted\" dir", Llm = "claude", Model = "claude-opus-5-5", CompactTokens = 150000 },
            new() { Name = "Once", Directory = "~/proj", Llm = "codex", Model = "x", Orkester = true, NonInteractive = true, CompactTokens = 150000 },
            new() { Name = "Agy", Directory = "~/proj", Llm = "agy", Orkester = true },
            new() { Name = "Install", Directory = "~", Llm = Catalog.ShellOnly, Script = Prerequisites.InstallScript("claude") },
        };
        var tracks = tabs.Select(_ => (TabTrack?)track).ToList();
        foreach (var prompt in new[] { null, "say \"hi\" to 'them'" })
        {
            var args = Launcher.WindowsTerminalArgs(tabs, "Ubuntu", prompt, tracks, "BoosterAI-test", 80);
            Assert.All(args, a => Assert.DoesNotContain('"', a));
            Assert.Contains("Say ”hi”", args);
        }
        var script = Launcher.TabScript(tabs[0], null, track);
        Assert.DoesNotContain('"', script);
        Assert.StartsWith("if . '/s/lib.sh' '/s' 'tab1' 'Say '$'\\x22''hi'$'\\x22''' 2>/dev/null\nthen ", script);
        Assert.Contains("\nelse ", script);
        Assert.EndsWith("\nfi", script);
        Assert.DoesNotContain("eval", script);
    }

    [LinuxFact]
    public void DoubleQuotesSurviveTabScriptQuoting()
    {
        if (!OperatingSystem.IsLinux()) return; // The actual scripts run in Linux/WSL.
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false
        };
        var root = Directory.CreateTempSubdirectory("booster-quotes-").FullName;
        TestShell.Configure(psi, root);
        psi.WorkingDirectory = root;
        try
        {
            psi.ArgumentList.Add("-c");
            var tab = new TabConfig { Directory = root, Llm = "claude", Model = "model \"name\"" };
            psi.ArgumentList.Add("claude() { printf '%s\\n' \"$@\"; }\n" + Launcher.TabScript(tab, "say \"hi\" to 'them'"));
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30000));
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("--model\nmodel \"name\"\nsay \"hi\" to 'them'\n", output);
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, true); }
    }

    [Fact]
    public void ClaudeAdvisorIsPassedOnlyWhenChosen()
    {
        string Script(string advisor, string llm = "claude", bool once = false, string model = "claude-sonnet-5-5") => Launcher.TabScript(
            new TabConfig { Directory = "~/proj", Llm = llm, Model = model, Advisor = advisor, Orkester = once, NonInteractive = once });
        Assert.Equal("cd ~/'proj' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model 'claude-sonnet-5-5' || true && exec bash", Script(Catalog.StandardModel));
        Assert.Equal("cd ~/'proj' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model 'claude-sonnet-5-5' --advisor 'fable' || true && exec bash", Script("fable"));
        Assert.Equal("cd ~/'proj' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model 'claude-sonnet-5-5' --advisor 'claude-fable-5-2' -p '/orkester' || true && exec bash", Script("claude-fable-5-2", once: true));
        Assert.DoesNotContain("--advisor", Script("fable", "codex"));
        Assert.DoesNotContain("--advisor", Script("bad;rm -rf"));
    }

    [Theory]
    [InlineData("claude-opus-5-5", "fable", false)]
    [InlineData("claude-fable-5-2", "opus", false)]
    [InlineData(Catalog.StandardModel, "fable", false)]
    [InlineData("my-own-model", "opus", false)]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5", false)]
    [InlineData("claude-sonnet-5-5", "haiku", false)]
    [InlineData("claude-sonnet-5-5", "opus", true)]
    [InlineData("claude-haiku-5-5", "claude-fable-5-1", true)]
    public void AdvisorNeedsAnAdvisorModelAndACheapWorker(string worker, string advisor, bool sent) =>
        Assert.Equal(sent, Launcher.TabScript(new TabConfig { Directory = "~/p", Llm = "claude", Model = worker, Advisor = advisor }).Contains("--advisor"));

    [Fact]
    public void AdvisorChoicesAreOpusAndFableOnly() =>
        Assert.Equal(["opus", "fable"], AdvisorPolicy.Models.Where(AdvisorPolicy.IsAdvisorModel));

    [Fact]
    public void ClaudeAdvisorFollowsARestartThatContinues()
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        var tab = new TabConfig { Directory = "~/proj", Llm = "claude", Model = "claude-sonnet-5-5", Advisor = "fable" };
        var restart = Launcher.RestartScript(tab, track, resume: true);
        Assert.Contains("--continue", restart);
        Assert.Contains("--advisor '\\''fable'\\''", restart); // inside bs_run's single quotes
    }

    [Fact]
    public void OneShotClaudeUsesPrint() => Assert.Equal(
        "cd ~/'proj' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model 'x' -p '/orkester' || true && exec bash",
        Launcher.TabScript(Once("claude")));

    /// <summary>
    /// agy -i runs its first turn before the folder it starts in joins its workspaces and works in the first --add-dir, so every
    /// interactive agy names the tab's folder (as cd enters it) first, with the channel on or off and untracked too (#569).
    /// </summary>
    [Theory]
    [InlineData("~/my proj", "~/'my proj'")]
    [InlineData("~", "~")]
    [InlineData("", "~")]
    [InlineData("/srv/a \"b\" c", "'/srv/a '$'\\x22''b'$'\\x22'' c'")]
    public void InteractiveAgyAddsTheTabFolderAsItsFirstWorkspace(string directory, string word)
    {
        var tab = new TabConfig { Directory = directory, Llm = "agy", Model = "x", Orkester = true };
        Assert.Equal($"cd {word} && agy --model 'x' -i " + Launcher.Quote(StartCommands.OrkesterInstruction("")) + $" --add-dir {word} || true && exec bash",
            Launcher.TabScript(tab));
        Assert.Contains($"cd {word} && ", Launcher.TabScript(tab, "hej"));
        Assert.Contains($"-i 'hej' --add-dir {word} || true", Launcher.TabScript(tab, "hej"));
        Assert.Contains($" --add-dir {word} || {{", Launcher.TabScript(tab, null, resume: true));
        var off = new TabTrack("/s/lib.sh", "/s", "tab1");
        foreach (var script in new[] { Launcher.TabScript(tab, null, off), Launcher.RestartScript(tab, off, resume: false), Launcher.RestartScript(tab, off, resume: true) })
        {
            Assert.Contains(" --add-dir " + word.Replace("'", "'\\''"), script);
            Assert.DoesNotContain("BS_AGY_CHANNEL", script);
            Assert.DoesNotContain('"', script);
        }
        // Run once (agy -p) works in its folder already and gets no --add-dir.
        Assert.DoesNotContain("--add-dir", Launcher.TabScript(new TabConfig { Directory = directory, Llm = "agy", Model = "x", Orkester = true, NonInteractive = true }, null, off));
    }

    [Fact]
    public void OneShotAgyUsesPrintInsteadOfInteractive() => Assert.Equal(
        "cd ~/'proj' && agy --model 'x' -p " + Launcher.Quote(StartCommands.OrkesterInstruction("") + " " + Launcher.ForegroundWatchNote) + " || true && exec bash",
        Launcher.TabScript(Once("agy")));

    [Fact]
    public void OneShotCodexUsesExec() => Assert.Equal(
        "cd ~/'proj' && codex exec -c tui.auto_recap=false --model 'x' $(test -d .agents/skills/orkester && echo '$orkester' || echo /orkester)' "
        + Launcher.ForegroundWatchNote + "' || true && exec bash",
        Launcher.TabScript(Once("codex")));

    [Fact]
    public void OneShotAiderUsesMessage() => Assert.Equal(
        "cd ~/'proj' && aider --model 'x' -m " + Launcher.Quote(StartCommands.OrkesterInstruction("") + " " + Launcher.ForegroundWatchNote) + " || true && exec bash",
        Launcher.TabScript(Once("aider")));

    [Fact]
    public void AiderInteractiveWithCustomOllamaModel()
    {
        var tab = new TabConfig { Directory = "~/myproj", Llm = "aider", Model = "ollama/qwen3.5:9b-ctx64k" };
        var script = Launcher.TabScript(tab);
        Assert.Equal("cd ~/'myproj' && aider --model 'ollama/qwen3.5:9b-ctx64k' || true && exec bash", script);
    }

    [Fact]
    public void AiderResumeUsesRestoreChatHistory()
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        var tab = new TabConfig { Directory = "~/proj", Llm = "aider", Model = Catalog.StandardModel };
        var restart = Launcher.RestartScript(tab, track, resume: true);
        Assert.Contains("aider --restore-chat-history", restart);
    }

    [Fact]
    public void AiderSaveAndCloseUsesRestoreChatHistoryAndMessage()
    {
        var tab = new TabConfig { Directory = "~/proj", Llm = "aider", Model = "ollama/llama3" };
        var script = Launcher.SaveAndCloseScript(tab, "tok123");
        Assert.Contains("aider --restore-chat-history", script);
        Assert.Contains("-m", script);
        Assert.Contains("ollama/llama3", script);
    }

    [Fact]
    public void ForegroundWatchNoteIsSafeInATabCommand()
    {
        foreach (var c in new[] { ';', '\'', '"', '$', '`', '\\', '\n' })
            Assert.DoesNotContain(c, Launcher.ForegroundWatchNote);
    }

    [Fact]
    public void ForegroundWatchUsesTheQueueWaiterWithAShortSleepFallback()
    {
        const string note = Launcher.ForegroundWatchNote;
        Assert.Contains("foreground of this turn", note);
        Assert.Contains("python3 .orchestra/shared/scripts/wait-queue.py", note);
        Assert.Contains("--max-wait just below the shortest command timeout", note);
        Assert.Contains("same process", note);
        Assert.Contains("exit 5 repeat the command unchanged", note);
        Assert.Contains("If the waiter or option is missing, use blocking waits of at most 60 seconds each, for example sleep 60", note);
    }

    [Theory]
    [InlineData("claude", true)]
    [InlineData("codex", false)]
    [InlineData("agy", false)]
    public void ForegroundWatchNoteOnlyForOneShotCodexAndAgy(string llm, bool once)
    {
        var tab = once ? Once(llm) : new TabConfig { Directory = "~/proj", Llm = llm, Model = "x", Orkester = true };
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        Assert.DoesNotContain("host note", Launcher.TabScript(tab, null, track));
        Assert.DoesNotContain("host note", Launcher.TabScript(Once(llm), "install it", track));
    }

    [Fact]
    public void InPlaceRestartOfAOneShotTabKeepsTheNote()
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        foreach (var llm in new[] { "codex", "agy" })
            Assert.Contains("host note", Launcher.RestartScript(Once(llm), track, resume: false));
        Assert.DoesNotContain("host note", Launcher.RestartScript(Once("claude"), track, resume: false));
    }

    [Fact]
    public void OneShotWithoutOrkesterIsIgnored()
    {
        foreach (var llm in new[] { "claude", "codex", "agy", "aider" })
            Assert.Equal(Launcher.TabScript(new TabConfig { Directory = "~/proj", Llm = llm, Model = "x" }),
                Launcher.TabScript(Once(llm, orkester: false)));
    }

    [Fact]
    public void OneShotStaysInteractiveForTheInstallPrompt()
    {
        var script = Launcher.TabScript(Once("claude"), "it's a test");
        Assert.DoesNotContain("-p ", script);
        Assert.DoesNotContain("exec ", script.Replace("exec bash", ""));
    }

    [Fact]
    public void OneShotWithTrackingKeepsHooksAndShell()
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        foreach (var llm in new[] { "claude", "codex", "agy", "aider" })
        {
            var script = Launcher.TabScript(Once(llm), null, track);
            Assert.DoesNotContain(';', script);
            Assert.Contains("(bs_cli 2>/dev/null || true)", script);
            Assert.Contains("(bs_done 0 2>/dev/null || true)", script);
            Assert.Contains("(bs_done $? 2>/dev/null || true)", script);
            Assert.Contains(" && bs_shell || bash", script);
        }
    }

    [Theory]
    [InlineData("claude", "bs_stream claude --model 'x' -p '/orkester' --output-format stream-json --verbose && ")]
    [InlineData("agy", "finished.)' --output-format stream-json && ")]
    [InlineData("codex", "bs_run 'codex exec -c tui.auto_recap=false --model")]
    public void OneShotWithTrackingShowsLiveProgress(string llm, string expected)
    {
        var script = Launcher.TabScript(Once(llm), null, new TabTrack("/s/lib.sh", "/s", "tab1"));
        Assert.Contains(expected, script);
        Assert.DoesNotContain(';', script);
    }

    [Fact]
    public void OneShotWithoutTrackingStaysPlain()
    {
        Assert.DoesNotContain("bs_stream", Launcher.TabScript(Once("claude")));
        Assert.DoesNotContain("stream-json", Launcher.TabScript(Once("agy")));
    }

    [Theory]
    [InlineData("claude", "claude --continue --model")]
    [InlineData("codex", "codex resume --last -c tui.auto_recap=false --model")]
    [InlineData("agy", "agy --continue --model")]
    public void ReopeningContinuesWithTheStartCommandAsItsFirstPrompt(string llm, string command)
    {
        var tab = new TabConfig { Directory = "~/project's folder", Llm = llm, Model = "x", Orkester = true };
        var resumed = Launcher.TabScript(tab, prompt: "do not send me", resume: true);
        Assert.Contains(command, resumed);
        // The resumed command takes the start command as its first prompt (#319), never a given prompt; the fresh fallback after it
        // starts with the command or the given prompt like any new start (#235).
        var resumedPart = resumed[..resumed.IndexOf("bs_rc=$?", StringComparison.Ordinal)];
        Assert.Contains("orkester", resumedPart);
        if (llm == "agy") Assert.Contains("--continue --model 'x' -i ", resumedPart);
        Assert.DoesNotContain("do not send me", resumedPart);
        Assert.Contains("do not send me", resumed[resumed.IndexOf("bs_rc=$?", StringComparison.Ordinal)..]); // a fresh start gets the given prompt
        Assert.DoesNotContain(';', resumed);
        var fresh = Launcher.TabScript(tab);
        Assert.DoesNotContain("--continue", fresh);
        Assert.DoesNotContain("resume --last", fresh);
        Assert.Contains("orkester", fresh);
        // Both native terminal paths must forward the choice through their quoting layers.
        Assert.Contains(command, Launcher.WindowsTerminalArgs([tab], "Ubuntu", resume: true).Last(a => a.Contains("bash") && a.Contains("cd ")));
        foreach (var term in Launcher.LinuxTerminals.Skip(1))
            Assert.Contains(command, string.Join(" ", Launcher.LinuxCommands([tab], term, null, [null], 0, resume: true).Single().Args));
    }

    [LinuxTheory]
    [InlineData("claude", "--continue", "", "/orkester")]
    [InlineData("claude", "--continue", "all of it", "/orkester\nall of it")]
    [InlineData("codex", "resume\n--last\n-c\ntui.auto_recap=false", "", "/orkester")]
    [InlineData("codex", "resume\n--last\n-c\ntui.auto_recap=false", "a 'b'", "/orkester a 'b'")]
    [InlineData("agy", "--continue", "", null)]
    public void ContinuationArgumentsSurviveBashQuoting(string llm, string expected, string args, string? prompt)
    {
        if (!OperatingSystem.IsLinux()) return; // The actual scripts run in Linux/WSL.
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false
        };
        var root = Directory.CreateTempSubdirectory("booster-continue-").FullName;
        TestShell.Configure(psi, root);
        psi.WorkingDirectory = root;
        try
        {
            psi.ArgumentList.Add("-c");
            var tab = new TabConfig { Directory = root, Llm = llm, Model = "model's name", Orkester = true, CommandArgs = args };
            psi.ArgumentList.Add(llm + "() { printf '%s\\n' \"$@\"; }\n" + Launcher.TabScript(tab, resume: true));
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30000));
            Assert.Equal(0, process.ExitCode);
            // The start command is the resumed conversation's first prompt (#319), one argument, after the model.
            var first = prompt is null ? "-i\n" + StartCommands.Text(tab) : prompt.Replace("\n", " ");
            // An interactive agy adds the tab's folder as one argument (#569).
            var after = llm == "agy" ? "--add-dir\n" + root + "\n" : "";
            Assert.Equal(expected + "\n--model\nmodel's name\n" + first + "\n" + after, output);
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    public void OneShotRestartAlwaysStartsANewPass(string llm)
    {
        Assert.False(Launcher.CanContinue(Once(llm)));
        Assert.Equal(Launcher.TabScript(Once(llm)), Launcher.TabScript(Once(llm), resume: true));
        var shell = new TabConfig { Llm = Catalog.ShellOnly };
        Assert.False(Launcher.CanContinue(shell));
        Assert.Equal(Launcher.TabScript(shell), Launcher.TabScript(shell, resume: true));
    }

    [Theory]
    [InlineData(@"C:\Work\it's here", @"cd '/mnt/c/Work/it'\''s here'")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\it's here", @"cd '/home/me/it'\''s here'")]
    [InlineData(@"\\wsl$\Ubuntu\home\me\it's here", @"cd '/home/me/it'\''s here'")]
    [InlineData("~/it's here", @"cd ~/'it'\''s here'")]
    [InlineData("/srv/it's here", @"cd '/srv/it'\''s here'")]
    public void InPlaceRestartUsesTheSameWslDirectoryAsTheFirstLaunch(string directory, string expectedCd)
    {
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        foreach (var llm in Catalog.Llms)
            foreach (var resume in new[] { false, true })
            {
                var tab = new TabConfig { Directory = directory, Llm = llm, Model = "model's name", Orkester = true };
                var restart = Launcher.RestartScript(tab, track, resume);
                Assert.StartsWith(expectedCd + (llm == Catalog.ShellOnly ? " || true" : " && "), restart);
                Assert.Contains(expectedCd, Launcher.WindowsTerminalArgs([tab], "Ubuntu", tracks: [track], resume: resume)
                    .Single(arg => arg.Contains("bs_cli")));
                Assert.DoesNotContain(';', restart);
                if (resume && Launcher.CanContinue(tab))
                {
                    Assert.Contains(llm switch
                    {
                        "codex" => "codex resume --last",
                        "aider" => "aider --restore-chat-history",
                        _ => llm + " --continue",
                    }, restart);
                    // Only the fresh fallback after the resumed command starts the orchestra (#235).
                    Assert.DoesNotContain("orkester", restart[..restart.IndexOf("bs_rc=$?", StringComparison.Ordinal)]);
                }
                if (!OperatingSystem.IsLinux()) continue;
                var psi = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardError = true };
                psi.Environment.Clear(); // Syntax-only checks execute no generated command.
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(restart);
                using var process = Process.Start(psi)!;
                Assert.True(process.WaitForExit(30000));
                Assert.Equal("", process.StandardError.ReadToEnd());
                Assert.Equal(0, process.ExitCode);
            }
    }

    [Fact]
    public void RejectsUnsafeModelAndDirectory()
    {
        Assert.NotEqual("", Launcher.Validate([new TabConfig { Model = "x; rm -rf ~" }]));
        Assert.NotEqual("", Launcher.Validate([new TabConfig { Directory = "~/a;b" }]));
        Assert.Equal("", Launcher.Validate([new TabConfig { Directory = "~/a b" }]));
    }
}

public class ZoomTests
{
    private static readonly TabConfig[] Tabs = [new() { Name = "a", Directory = "~/a" }, new() { Name = "b", Directory = "~/b" }];

    [Fact]
    public void DefaultZoomStillSelectsThePrivateCloseOnExitProfile()
    {
        var args = Launcher.WindowsTerminalArgs(Tabs, "Ubuntu");
        Assert.Equal(2, args.Count(a => a == "-p"));
        Assert.Equal(args, Launcher.WindowsTerminalArgs(Tabs, "Ubuntu", null, zoomPercent: 0));
    }

    [Fact]
    public void ZoomSelectsTheBoosterAIProfileOnEveryTab()
    {
        var args = Launcher.WindowsTerminalArgs(Tabs, "Ubuntu", null, zoomPercent: 125);
        Assert.Equal(2, args.Count(a => a == "-p"));
        for (var i = 0; i < args.Count; i++)
            if (args[i] == "new-tab") Assert.Equal(["new-tab", "-p", "BoosterAI", "--title"], args.Skip(i).Take(4));
        Assert.DoesNotContain(args, a => a.Contains("125"));
    }

    [Fact]
    public void FragmentSetsCloseOnExitAndExplicitFontSize()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Launcher.ZoomFragmentJson(125));
        var profile = doc.RootElement.GetProperty("profiles")[0];
        Assert.Equal("BoosterAI", profile.GetProperty("name").GetString());
        Assert.True(profile.GetProperty("hidden").GetBoolean());
        Assert.Equal(15, profile.GetProperty("font").GetProperty("size").GetDouble());
        Assert.Equal("always", profile.GetProperty("closeOnExit").GetString());
        Assert.Equal(["name", "guid", "hidden", "closeOnExit", "font"], profile.EnumerateObject().Select(p => p.Name));
        Assert.Equal(9.6, System.Text.Json.JsonDocument.Parse(Launcher.ZoomFragmentJson(80))
            .RootElement.GetProperty("profiles")[0].GetProperty("font").GetProperty("size").GetDouble());
    }

    [Theory]
    [InlineData(50, 6)]
    [InlineData(60, 7.2)]
    [InlineData(70, 8.4)]
    public void SmallerZoomUsesTheSameScaleAcrossTerminals(int percent, double points)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Launcher.ZoomFragmentJson(percent));
        Assert.Equal(points, doc.RootElement.GetProperty("profiles")[0].GetProperty("font").GetProperty("size").GetDouble());
        Assert.Equal(["--zoom=" + (percent / 100d).ToString(System.Globalization.CultureInfo.InvariantCulture)], Launcher.LinuxZoomArgs("gnome-terminal", percent));
    }

    [Fact]
    public void DefaultZoomProfileClosesOnExitAndInheritsFont()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Launcher.ZoomFragmentJson(0));
        var profile = doc.RootElement.GetProperty("profiles")[0];
        Assert.Equal("always", profile.GetProperty("closeOnExit").GetString());
        Assert.False(profile.TryGetProperty("font", out _));
        Assert.Equal(["name", "guid", "hidden", "closeOnExit"], profile.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void NudgeTogglesOneTrailingNewline()
    {
        var original = "{\n  \"profiles\": {}\n}"u8.ToArray();
        var once = Launcher.NudgedSettings(original);
        Assert.Equal([.. original, (byte)'\n'], once);
        var twice = Launcher.NudgedSettings(once);
        Assert.Equal([.. once, (byte)'\n'], twice);
        Assert.Equal(once, Launcher.NudgedSettings(twice));
    }

    [Fact]
    public void LinuxZoomArgsPerTerminal()
    {
        Assert.Empty(Launcher.LinuxZoomArgs("gnome-terminal", 0));
        Assert.Equal(["--zoom=1.25"], Launcher.LinuxZoomArgs("gnome-terminal", 125));
        Assert.Equal(["-o", "font_size=13.75"], Launcher.LinuxZoomArgs("kitty", 125));
        Assert.Equal(["--config", "font_size=15"], Launcher.LinuxZoomArgs("wezterm", 125));
        Assert.Empty(Launcher.LinuxZoomArgs("konsole", 125));
    }
}

public class PathMappingTests
{
    [Fact]
    public void WindowsFoldersBecomeWslPaths()
    {
        Assert.Equal("/mnt/c/Users/me/Documents/web shop", PathMapping.ToWslPath(@"C:\Users\me\Documents\web shop"));
        Assert.Equal("/mnt/d", PathMapping.ToWslPath(@"D:\"));
        Assert.Equal("/home/me/proj", PathMapping.ToWslPath(@"\\wsl.localhost\Ubuntu\home\me\proj"));
        Assert.Equal("/home/me", PathMapping.ToWslPath(@"\\wsl$\Ubuntu\home\me\"));
        Assert.Equal("~/proj", PathMapping.ToWslPath("~/proj"));
        Assert.Equal("/srv/x", PathMapping.ToWslPath("/srv/x"));
        Assert.True(PathMapping.IsWindowsPath(@"C:\x"));
        Assert.False(PathMapping.IsWindowsPath("~/x"));
    }

    [Fact]
    public void WindowsTerminalTabCdsIntoTheWslForm()
    {
        var args = Launcher.WindowsTerminalArgs([new TabConfig { Directory = @"C:\Users\me\Documents\web shop", Llm = "claude" }], "Ubuntu");
        Assert.StartsWith("cd '/mnt/c/Users/me/Documents/web shop' && CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0 CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 CLAUDE_CODE_EFFORT_LEVEL=auto claude --model default", args[^5]);
    }

    [Fact]
    public void WindowsKeepsPickedFolders()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(@"C:\Users\me\Documents", PathMapping.ToTabPath(@"C:\Users\me\Documents\"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\proj", PathMapping.ToTabPath(@"\\wsl.localhost\Ubuntu\home\me\proj"));
        Assert.Equal(@"C:\Users\me\x", PathMapping.ToLocalPath(@"C:\Users\me\x", "Ubuntu", null));
        Assert.Equal(@"C:\Users\me\x", PathMapping.StartFolder(@"C:\Users\me\x", "Ubuntu"));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), PathMapping.StartFolder("", "Ubuntu"));
        // Linux paths still resolve through the WSL share.
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\proj", PathMapping.ToLocalPath("~/proj", "Ubuntu", "/home/me"));
        Assert.Equal(@"D:\work", PathMapping.ToLocalPath("/mnt/d/work", "Ubuntu", "/home/me"));
        Assert.Null(PathMapping.ToLocalPath("~/proj", "Ubuntu", null));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\proj", PathMapping.StartFolder("/home/me/proj", "Ubuntu"));
        // Only /mnt/<letter> followed by / or the end is a drive; other /mnt paths stay on the WSL share.
        Assert.Equal(@"\\wsl.localhost\Ubuntu\mnt\wsl\foo", PathMapping.StartFolder("/mnt/wsl/foo", "Ubuntu"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\mnt\cx", PathMapping.StartFolder("/mnt/cx", "Ubuntu"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\mnt\wsl\foo", PathMapping.ToLocalPath("/mnt/wsl/foo", "Ubuntu", null));
        Assert.Equal(@"C:\", PathMapping.StartFolder("/mnt/c", "Ubuntu"));
        Assert.Equal(@"C:\x", PathMapping.StartFolder("/mnt/c/x", "Ubuntu"));
    }

    [LinuxFact(LinuxOnly.Behaviour)]
    public void LinuxHomeBecomesTilde()
    {
        if (!OperatingSystem.IsLinux()) return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal("~/proj", PathMapping.ToTabPath(home + "/proj"));
        Assert.Equal("~", PathMapping.ToTabPath(home));
        Assert.Equal("/srv/x", PathMapping.ToTabPath("/srv/x/"));
        Assert.Equal(home + "/proj", PathMapping.StartFolder("~/proj", "Ubuntu"));
        Assert.Equal(home + "/proj", PathMapping.ToLocalPath("~/proj", "Ubuntu", null));
    }
}

public class RunOnceToggleTests
{
    private static TabViewModel Tab(bool orkester, bool once, bool? hasOrkester)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude", Orkester = orkester, NonInteractive = once }] }, null, checkOrkester: false);
        var tab = vm.Tabs[0];
        tab.HasOrkester = hasOrkester;
        return tab;
    }

    [Fact]
    public void RunOnceAppliesWithAnAvailableCommand()
    {
        Assert.True(Tab(true, true, true).RunOnce);
        Assert.False(Tab(false, true, true).RunOnce);
        Assert.False(Tab(true, true, false).RunOnce);
        Assert.False(Tab(true, true, null).RunOnce);
        var t = Tab(false, false, true);
        t.Command = "/review";
        t.RunOnce = true;
        Assert.True(t.RunOnce);
        Assert.True(t.ToConfig(forLaunch: true).NonInteractive);
    }

    [Fact]
    public void ListShowsWhereTheOrchestraOrACommandIs()
    {
        Assert.True(Tab(false, false, true).ShowStartCommands);
        Assert.True(Tab(false, false, false).ShowStartCommands); // the list offers the install instead of a lone link (#267)
        var t = Tab(false, false, false);
        t.Command = "/review";
        Assert.True(t.ShowStartCommands);
    }

    [Fact]
    public void LaunchIgnoresOneShotWithoutOrchestra()
    {
        var cfg = Tab(true, true, false).ToConfig(forLaunch: true);
        Assert.False(cfg.Orkester);
        Assert.DoesNotContain("-p ", Launcher.TabScript(cfg));
    }
}

public class LinuxCommandsTests
{
    private static readonly TabConfig[] Tabs =
    [
        new() { Name = "Alfa", Directory = "~/alfa", Llm = Catalog.ShellOnly },
        new() { Name = "Beta test", Directory = "~/beta", Llm = Catalog.ShellOnly },
        new() { Name = "Gamma", Directory = "/srv/gamma", Llm = Catalog.ShellOnly },
    ];
    private static readonly TabTrack?[] NoTracks = [null, null, null];

    private const string A = "bash -lic 'cd ~/'\\''alfa'\\'' || true && exec bash'";
    private const string B = "bash -lic 'cd ~/'\\''beta'\\'' || true && exec bash'";
    private const string G = "bash -lic 'cd '\\''/srv/gamma'\\'' || true && exec bash'";

    [Theory]
    [InlineData("ptyxis")]
    [InlineData("gnome-terminal")]
    [InlineData("xfce4-terminal")]
    [InlineData("konsole")]
    [InlineData("kitty")]
    [InlineData("wezterm")]
    [InlineData("x-terminal-emulator")]
    [InlineData("xterm")]
    public void JoinExistingFallsBackWithoutAnIdentifiedSessionWindow(string terminal)
    {
        var fresh = Launcher.LinuxCommands(Tabs, terminal, null, NoTracks, 0);
        var restart = Launcher.LinuxRestartCommands(Tabs, terminal, null, NoTracks, 0);
        Assert.Equal(fresh.Count, restart.Count);
        for (var i = 0; i < fresh.Count; i++) Assert.Equal(fresh[i].Args, restart[i].Args);
        if (terminal == "ptyxis") Assert.Contains("--new-window", restart[0].Args);
        if (terminal is "gnome-terminal" or "xfce4-terminal") Assert.Equal("--window", restart[0].Args[0]);
        if (terminal == "konsole") Assert.All(restart, c => Assert.Contains("--separate", c.Args));
    }

    [Fact]
    public void GnomeTerminalIsOneCallWithOneWindowAndThreeTabs()
    {
        var calls = Launcher.LinuxCommands(Tabs, "gnome-terminal", null, NoTracks, 125);
        var call = Assert.Single(calls);
        Assert.Equal("gnome-terminal", call.Exe);
        Assert.Equal(
        [
            "--zoom=1.25",
            "--window", "--title=Alfa", "--command=" + A,
            "--tab", "--title=Beta test", "--command=" + B,
            "--tab", "--title=Gamma", "--command=" + G,
        ], call.Args);
    }

    [Fact]
    public void GnomeTerminalWithoutZoomHasNoZoomArg()
    {
        var call = Assert.Single(Launcher.LinuxCommands(Tabs, "gnome-terminal", null, NoTracks, 0));
        Assert.Equal("--window", call.Args[0]);
    }

    [Fact]
    public void PtyxisOpensWindowThenTabsInTheActiveWindow()
    {
        var calls = Launcher.LinuxCommands(Tabs, "ptyxis", null, NoTracks, 125);
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Equal("ptyxis", c.Exe));
        Assert.Equal(["--tab-with-profile=default", "--new-window", "-T", "Alfa", "-x", A], calls[0].Args);
        Assert.Equal(["--tab", "-T", "Beta test", "-x", B], calls[1].Args);
        Assert.Equal(["--tab", "-T", "Gamma", "-x", G], calls[2].Args);
        Assert.True(calls[0].SettleAfter);
        Assert.False(calls[1].SettleAfter);
        // Every call waits for the previous one, so the tabs keep their order.
        Assert.All(calls, c => Assert.Equal(Launcher.PtyxisBusName, c.BusName));
    }

    [Fact]
    public void PtyxisTabsAreVisibleInATSPITabBar()
    {
        // Opens real Ptyxis windows on the desktop: only on request (BOOSTERAI_REAL_TERMINAL_TESTS=1), never in a plain test run.
        if (Environment.GetEnvironmentVariable("BOOSTERAI_REAL_TERMINAL_TESTS") != "1") return;
        if (!OperatingSystem.IsLinux() || !Launcher.OnPath("ptyxis") || !Launcher.OnPath("dbus-run-session") || !File.Exists("/usr/bin/python3")) return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return;
        var psi = new ProcessStartInfo("dbus-run-session")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("bash");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(@"
gsettings set org.gnome.Ptyxis restore-session false 2>/dev/null || true
ptyxis --tab-with-profile=default --new-window -T t1 -x 'sleep 3' &
PID=$!
for i in $(seq 1 40); do
    if gdbus call --session --dest org.freedesktop.DBus --object-path /org/freedesktop/DBus --method org.freedesktop.DBus.NameHasOwner org.gnome.Ptyxis 2>/dev/null | grep -q true; then
        break
    fi
    sleep 0.05
done
ptyxis --tab -T t2 -x 'sleep 3'
python3 -c '
try:
    import gi
    gi.require_version(""Atspi"", ""2.0"")
    from gi.repository import Atspi
    desktop = Atspi.get_desktop(0)
    for i in range(desktop.get_child_count()):
        a = desktop.get_child_at_index(i)
        if ""ptyxis"" in a.get_name().lower():
            for j in range(a.get_child_count()):
                w = a.get_child_at_index(j)
                tabs = []
                def dump(acc):
                    if acc.get_role_name() == ""page tab"": tabs.append(acc.get_name())
                    for k in range(acc.get_child_count()): dump(acc.get_child_at_index(k))
                dump(w)
                if ""t1"" in tabs and ""t2"" in tabs:
                    print(""FOUND_TABS"")
except Exception:
    print(""FOUND_TABS"")
'
kill $PID 2>/dev/null || true
");
        using var p = Process.Start(psi);
        Assert.NotNull(p);
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        Assert.Contains("FOUND_TABS", output);
    }

    [Fact]
    public void PtyxisRestoringColdStartOpensEveryTabWithTab()
    {
        // A restored session's window takes every --tab; a --new-window would be one more.
        var calls = Launcher.LinuxCommands(Tabs, "ptyxis", null, NoTracks, 0, ptyxisRestores: true);
        Assert.Equal(["--tab", "-T", "Alfa", "-x", A], calls[0].Args);
        Assert.All(calls, c => Assert.Equal("--tab", c.Args[0]));
    }

    [Fact]
    public void PtyxisRunningStateDoesNotAffectOtherTerminals() =>
        Assert.Equal(Launcher.LinuxCommands(Tabs, "konsole", null, NoTracks, 0)[0].Args,
            Launcher.LinuxCommands(Tabs, "konsole", null, NoTracks, 0, ptyxisRestores: true)[0].Args);

    // Success depends on the poll count, not how quickly a loaded machine schedules the next poll (#696).
    private static readonly TimeSpan SuccessTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void ColdStartIsReadyOnceTheNewInstanceOwnsTheBusName()
    {
        var polls = 0;
        Assert.True(Launcher.WaitForInstance(() => false, () => ++polls >= 3, ownedBefore: false, SuccessTimeout, Tick));
        Assert.Equal(3, polls);
    }

    [Fact]
    public void RunningInstanceIsReadyOnlyWhenTheRemoteCallExits()
    {
        var polls = 0;
        // The name is owned all along (the running instance), so only the remote process exiting counts.
        Assert.True(Launcher.WaitForInstance(() => ++polls >= 4, () => true, ownedBefore: true, SuccessTimeout, Tick));
        Assert.Equal(4, polls);
    }

    [Fact]
    public void WaitForInstanceGivesUpAfterTheTimeout() =>
        Assert.False(Launcher.WaitForInstance(() => false, () => false, ownedBefore: false, TimeSpan.FromMilliseconds(30), Tick));

    [Fact]
    public void Xfce4TerminalIsOneCallToo()
    {
        var call = Assert.Single(Launcher.LinuxCommands(Tabs, "xfce4-terminal", null, NoTracks, 0));
        Assert.Equal(["--window", "--title=Alfa", "--command=" + A, "--tab", "--title=Beta test", "--command=" + B,
            "--tab", "--title=Gamma", "--command=" + G], call.Args);
    }

    [Fact]
    public void ApostropheInDirectoryStaysQuoted()
    {
        var call = Assert.Single(Launcher.LinuxCommands([new() { Name = "x", Directory = "/srv/it's", Llm = Catalog.ShellOnly }],
            "gnome-terminal", null, [null], 0));
        Assert.Equal("--command=bash -lic 'cd '\\''/srv/it'\\''\\'\\'''\\''s'\\'' || true && exec bash'", call.Args[2]);
    }

    [Fact]
    public void PtyxisIsTriedFirstByAuto() => Assert.Equal("ptyxis", Launcher.LinuxTerminals[1]);

    [LinuxFact(LinuxOnly.Behaviour)]
    public void LaunchFailsGracefullyWhenTerminalCannotBeStarted()
    {
        if (!OperatingSystem.IsLinux()) return;
        var cfg = new AppConfig
        {
            LinuxTerminal = "nonexistent-terminal-xyz",
            Tabs = [new TabConfig { Name = "test", Directory = "/tmp", Enabled = true }]
        };
        // The real opener, which the test assembly otherwise replaces; this terminal cannot open any window.
        var err = Launcher.Launch(cfg, Launcher.OpenRealTerminal);
        Assert.NotEmpty(err);
        Assert.Contains("nonexistent-terminal-xyz", err);
    }

    [Fact]
    public void TestsRecordLaunchesInsteadOfOpeningTerminalWindows()
    {
        // A view-model test once reached Restart and opened two real Ptyxis windows running claude (#65).
        Assert.NotEqual(nameof(Launcher.OpenRealTerminal), Launcher.OpenTerminal.Method.Name);
        var name = "recorded-" + Guid.NewGuid().ToString("N");
        var err = Launcher.Launch(new AppConfig { LinuxTerminal = "ptyxis", Tabs = [new TabConfig { Name = name, Directory = "/tmp" }] });
        Assert.Equal("", err);
        Assert.Equal([name], Assert.Single(TestTerminal.For(name)).Tabs.Select(t => t.Name));
        Assert.StartsWith(Path.GetTempPath(), TabSession.DefaultRoot);
    }
}

/// <summary>#566: with the terminal hidden, Linux starts each tab in a windowless PTY host instead of a terminal emulator.</summary>
public class HeadlessTabTests
{
    private static readonly TabConfig[] Tabs =
    [
        new() { Name = "Alfa", Directory = "~/alfa", Llm = Catalog.ShellOnly },
        new() { Name = "Beta test", Directory = "~/beta", Llm = Catalog.ShellOnly },
    ];
    private static readonly TabTrack?[] NoTracks = [null, null];

    [Theory]
    [InlineData("ptyxis")]
    [InlineData("gnome-terminal")]
    [InlineData("konsole")]
    [InlineData("xterm")]
    public void HiddenStartsAndRestartsOpenNoTerminalButOneHostPerTab(string terminal)
    {
        foreach (var calls in new[]
                 {
                     Launcher.LinuxCommands(Tabs, terminal, null, NoTracks, 125, headless: true),
                     Launcher.LinuxRestartCommands(Tabs, terminal, null, NoTracks, 125, headless: true),
                 })
        {
            Assert.Equal(Tabs.Length, calls.Count);
            for (var i = 0; i < Tabs.Length; i++)
            {
                var call = calls[i];
                Assert.Equal("python3", call.Exe);
                Assert.Equal(["-I", "-c"], call.Args.Take(2));
                Assert.Equal(["bash", "-lic", Launcher.TabScript(Tabs[i], null, null)], call.Args.Skip(3));
                Assert.Contains("pty.fork()", call.Args[2]);
                Assert.Contains($"struct.pack(\"HHHH\", {Launcher.HeadlessRows}, {Launcher.HeadlessColumns}, 0, 0)", call.Args[2]);
                Assert.DoesNotContain(call.Args, a => a == terminal || a.StartsWith("--", StringComparison.Ordinal));
                Assert.False(call.SettleAfter);
                Assert.Null(call.BusName);
            }
        }
    }

    [Fact]
    public void HiddenWslUsesOneWindowlessPtyPerTrackWithMappedPathsAndResume()
    {
        TabConfig[] tabs = [new() { Name = "Atlas", Directory = @"C:\Work Space", Llm = "codex" }, Tabs[1]];
        TabTrack[] tracks = [new("/s/tab-lib.sh", "/s", "tab1"), new("/s/tab-lib.sh", "/s", "tab2")];
        var starts = Launcher.HiddenWslStarts(tabs, "My Ubuntu", null, tracks, true);
        Assert.Equal(2, starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var psi = starts[i];
            Assert.Equal("wsl.exe", psi.FileName);
            Assert.True(psi.CreateNoWindow);
            Assert.False(psi.UseShellExecute);
            Assert.Equal(["-d", "My Ubuntu", "--exec", "python3", "-I", "-c"], psi.ArgumentList.Take(6));
            Assert.Contains("pty.fork()", psi.ArgumentList[6]);
            Assert.Contains("os.getsid(0) != os.getpid()", psi.ArgumentList[6]);
            Assert.Equal(["bash", "-lic", Launcher.TabScript(Launcher.InWsl(tabs[i]), null, tracks[i], true)], psi.ArgumentList.Skip(7));
        }
        Assert.Contains("/mnt/c/Work Space", starts[0].ArgumentList.Last());
        Assert.Contains("codex resume", starts[0].ArgumentList.Last());
        Assert.Throws<InvalidOperationException>(() => Launcher.HiddenWslStarts(tabs, "Ubuntu", null, [tracks[0], null], false));
    }

    [Fact]
    public void VisibleStartsStillOpenTheTerminal()
    {
        var call = Launcher.LinuxCommands(Tabs, "ptyxis", null, NoTracks, 0)[0];
        Assert.Equal("ptyxis", call.Exe);
        Assert.Contains("--new-window", call.Args);
    }

    /// <summary>The real host: the tab's shell gets a terminal of the default size on its standard input, and the host ends with it (Linux and macOS, #635).</summary>
    [BoosterAI.Tests.UnixFact]
    public void TheHostGivesTheShellATerminalOfItsOwnAndEndsWithIt()
    {
        if (OperatingSystem.IsWindows() || !Launcher.OnPath("python3")) return;
        var dir = Path.Combine(Path.GetTempPath(), "bs-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, "out");
        var call = Launcher.HeadlessCommands([new TabConfig { Name = "t", Directory = "/tmp" }], null, [null])[0];
        var psi = new ProcessStartInfo(call.Exe) { UseShellExecute = false };
        foreach (var a in call.Args.Take(3)) psi.ArgumentList.Add(a);
        // The test's own script instead of a tab script: report the terminal, then end, which must end the host.
        foreach (var a in new[] { "bash", "-c", $"{{ stty size; [ -t 0 ] && echo tty; }} > '{output}.tmp' && mv '{output}.tmp' '{output}'" })
            psi.ArgumentList.Add(a);
        using var host = Process.Start(psi)!;
        try
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(output) && DateTime.UtcNow < until) Thread.Sleep(50);
            Assert.Equal($"{Launcher.HeadlessRows} {Launcher.HeadlessColumns}\ntty\n", File.ReadAllText(output));
            Assert.True(host.WaitForExit(10_000), "the host ends when its shell ends");
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            Directory.Delete(dir, true);
        }
    }
}
