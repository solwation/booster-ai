using System.Diagnostics;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class EffortTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-effort-").FullName;
    private readonly string _language = Loc.Language;

    public EffortTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Fact]
    public void CatalogListsSupportedEffortsPerAgent()
    {
        Assert.Equal(["standard", "low", "medium", "high", "xhigh", "max"], Catalog.EffortsFor("claude"));
        Assert.Equal(["standard", "low", "medium", "high", "xhigh", "max"], Catalog.EffortsFor("codex"));
        Assert.Equal(["standard", "none", "low", "medium", "high", "xhigh", "max"], Catalog.EffortsFor("agy"));
        foreach (var llm in new[] { Catalog.ShellOnly, "aider", "interpreter", "openhands", "unknown" })
        {
            Assert.False(Catalog.SupportsEffort(llm));
            Assert.Equal([Catalog.StandardEffort], Catalog.EffortsFor(llm));
        }
        foreach (var llm in new[] { "claude", "codex", "agy" }) Assert.True(Catalog.SupportsEffort(llm));
    }

    [Theory]
    [InlineData("standard", true)]
    [InlineData("none", true)]
    [InlineData("low", true)]
    [InlineData("medium", true)]
    [InlineData("high", true)]
    [InlineData("xhigh", true)]
    [InlineData("max", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("HIGH", false)]
    [InlineData("ultra", false)]
    [InlineData("high; rm -rf ~", false)]
    [InlineData("$(id)", false)]
    public void CatalogValidatesSafeEffortLevels(string? effort, bool expected) =>
        Assert.Equal(expected, Catalog.IsSafeEffort(effort));

    [Fact]
    public void LauncherValidateRejectsUnsafeEffortAndAllowsValidOrEmpty()
    {
        Assert.NotEqual("", Launcher.Validate([new TabConfig { Name = "A", Llm = "claude", Effort = "high; rm -rf" }]));
        Assert.NotEqual("", Launcher.Validate([new TabConfig { Name = "A", Llm = "codex", Effort = "ultra" }]));
        Assert.Equal("", Launcher.Validate([new TabConfig { Name = "A", Llm = "claude", Effort = "high" }]));
        Assert.Equal("", Launcher.Validate([new TabConfig { Name = "A", Llm = "agy", Effort = "none" }]));
        Assert.Equal("", Launcher.Validate([new TabConfig { Name = "A", Llm = "claude", Effort = "" }]));
        Assert.Equal("", Launcher.Validate([new TabConfig { Name = "A", Llm = "claude", Effort = Catalog.StandardEffort }]));
    }

    [Fact]
    public void ConfigSaveLoadAndBackwardsCompatibilityPreserveEffort()
    {
        var legacy = ConfigStore.Parse("""{"Tabs":[{"Name":"Old","Llm":"claude","Model":"claude-opus-5-5"}]}""")!;
        Assert.Equal(Catalog.StandardEffort, legacy.Tabs[0].Effort);

        var blank = ConfigStore.Parse("""{"Tabs":[{"Name":"Blank","Llm":"codex","Effort":""}]}""")!;
        Assert.Equal(Catalog.StandardEffort, blank.Tabs[0].Effort);

        var cfg = new AppConfig
        {
            Tabs =
            [
                new()
                {
                    Name = "Atlas",
                    Directory = _root,
                    Llm = "claude",
                    Model = "claude-opus-5-5",
                    Effort = "high",
                    EffortMemory = new() { ["claude"] = "high", ["codex"] = "xhigh" },
                    SubTabs = [new() { Name = "Review", Llm = "agy", Effort = "none" }],
                },
            ],
        };
        ConfigStore.Save(cfg);
        var loaded = ConfigStore.Parse(File.ReadAllText(ConfigStore.PathOnDisk))!;
        Assert.Equal("high", loaded.Tabs[0].Effort);
        Assert.Equal("xhigh", loaded.Tabs[0].EffortMemory!["codex"]);
        Assert.Equal("none", loaded.Tabs[0].SubTabs[0].Effort);
        var copy = ConfigStore.Copy(loaded);
        Assert.Equal("high", copy.Tabs[0].Effort);
        Assert.Equal(loaded.Tabs[0].EffortMemory, copy.Tabs[0].EffortMemory);
    }

    [Fact]
    public void EffortMemoryRemembersPerAgentAndAccount()
    {
        var work = new AgentAccount { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" };
        using var vm = new MainViewModel(new AppConfig
        {
            Accounts = [work],
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Effort = "high" }],
        });
        var tab = vm.Tabs[0];

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "claude" && c.AccountId == "claude-work");
        tab.Effort = "low";

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "codex");
        tab.Effort = "xhigh";

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "agy");
        tab.Effort = "none";

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "claude" && c.AccountId == "");
        Assert.Equal("high", tab.Effort);

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "claude" && c.AccountId == "claude-work");
        Assert.Equal("low", tab.Effort);

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "codex");
        Assert.Equal("xhigh", tab.Effort);

        tab.SelectedAgentChoice = tab.AgentChoices.First(c => c.Llm == "agy");
        Assert.Equal("none", tab.Effort);

        var child = vm.AddSubTab(tab);
        Assert.Equal("none", child.Effort);
        child.Effort = "max";
        Assert.Equal("none", tab.Effort);
    }

    [Theory]
    [InlineData("claude", "low", "--effort 'low'")]
    [InlineData("claude", "medium", "--effort 'medium'")]
    [InlineData("claude", "high", "--effort 'high'")]
    [InlineData("claude", "xhigh", "--effort 'xhigh'")]
    [InlineData("claude", "max", "--effort 'max'")]
    [InlineData("agy", "none", "--effort 'none'")]
    [InlineData("agy", "low", "--effort 'low'")]
    [InlineData("agy", "max", "--effort 'max'")]
    public void LauncherPassesEffortFlagForClaudeAndAgy(string llm, string effort, string expectedFlag)
    {
        var script = Launcher.TabScript(new TabConfig { Name = "T", Directory = "~/proj", Llm = llm, Effort = effort });
        Assert.Contains(expectedFlag, script);
        Assert.DoesNotContain('"', script);
        Assert.DoesNotContain(';', script);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public void LauncherPassesCodexReasoningEffortWithoutRawDoubleQuotes(string effort)
    {
        var tab = new TabConfig { Name = "T", Directory = "~/proj", Llm = "codex", Model = "gpt-6.2-sol", Effort = effort };
        var script = Launcher.TabScript(tab);
        Assert.Contains("-c " + Launcher.Quote($"model_reasoning_effort=\"{effort}\""), script);
        Assert.DoesNotContain('"', script);
        Assert.DoesNotContain(';', script);

        var wtArgs = Launcher.WindowsTerminalArgs([tab], "Ubuntu");
        Assert.All(wtArgs, a => Assert.DoesNotContain('"', a));
    }

    [LinuxFact]
    public void CodexEffortArgumentEvaluatesToExactTomlStringInBash()
    {
        if (!OperatingSystem.IsLinux()) return;
        var arg = Launcher.EffortArgument("codex", "xhigh");
        using var p = Process.Start(new ProcessStartInfo("bash")
        {
            ArgumentList = { "-c", "printf '%s\\n' " + arg },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(5000));
        Assert.Equal(0, p.ExitCode);
        Assert.Equal("-c\nmodel_reasoning_effort=\"xhigh\"\n", output);
    }

    [Theory]
    [InlineData("claude", "standard")]
    [InlineData("claude", "none")]
    [InlineData("codex", "standard")]
    [InlineData("codex", "none")]
    [InlineData("agy", "standard")]
    [InlineData("skal", "high")]
    [InlineData("aider", "high")]
    [InlineData("interpreter", "high")]
    [InlineData("openhands", "high")]
    public void LauncherOmitsEffortFlagWhenStandardOrUnsupported(string llm, string effort)
    {
        var script = Launcher.TabScript(new TabConfig { Name = "T", Directory = "~/proj", Llm = llm, Effort = effort });
        Assert.DoesNotContain("--effort", script);
        Assert.DoesNotContain("model_reasoning_effort", script);
    }

    [Fact]
    public void ChangingEffortOnRunningTabMarksChangedAndResumes()
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Model = "claude-opus-5-5", Effort = "standard" }],
        });
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);

        Assert.False(tab.IsChanged);
        tab.Effort = "high";
        Assert.True(tab.IsChanged);
        Assert.True(tab.RestartResumes);

        var track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        var restart = Launcher.RestartScript(tab.ToConfig(forLaunch: true), track, resume: true);
        Assert.Contains("--effort", restart);
        Assert.Contains("high", restart);
        Assert.Contains("--continue", restart);

        tab.Effort = "standard";
        Assert.False(tab.IsChanged);
    }

    [Fact]
    public void MainWindowAndTerminalViewDisplayNonStandardEffortWithoutStandardClutter()
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs =
            [
                new() { Name = "Atlas", Directory = _root, Llm = "claude", Model = "claude-opus-5-5", Effort = "standard" },
                new() { Name = "Shell", Directory = _root, Llm = Catalog.ShellOnly, Effort = "high" },
            ],
        });
        var tab = vm.Tabs[0];
        using var terminal = new TerminalViewModel(tab, () => null);

        Assert.Equal("claude · claude-opus-5-5", tab.AgentModelChoiceText);
        Assert.Equal("claude-opus-5-5", tab.PeekModelText);
        Assert.Equal("claude · claude-opus-5-5", terminal.AgentModelText);
        Assert.Equal("claude-opus-5-5", terminal.ModelText);

        tab.Effort = "high";
        Assert.Equal("claude · claude-opus-5-5 · high", tab.AgentModelChoiceText);
        Assert.Equal("claude-opus-5-5 · high", tab.PeekModelText);
        Assert.Equal("claude · claude-opus-5-5 · high", terminal.AgentModelText);
        Assert.Equal("claude-opus-5-5 · high", terminal.ModelText);

        var shell = vm.Tabs[1];
        using var shellTerm = new TerminalViewModel(shell, () => null);
        Assert.DoesNotContain("high", shell.AgentModelChoiceText);
        Assert.DoesNotContain("high", shellTerm.AgentModelText);
    }

    [Fact]
    public Task PickerBrowsingDraftsEffortAndApplyRestartsRunningTab() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Model = "claude-opus-5-5", Effort = "medium" }],
        });
        vm.ShowSampleAgents();
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);

        using var picker = new AgentModelPickerViewModel(tab);
        Assert.True(picker.SupportsEffort);
        Assert.Contains("medium", picker.CurrentText);
        Assert.Contains("medium", picker.DraftText);

        // Browsing effort never mutates the live tab.
        picker.Effort = "xhigh";
        Assert.Contains("xhigh", picker.DraftText);
        Assert.Equal("medium", tab.Effort);
        Assert.False(tab.IsChanged);

        // Switching to shell hides effort support; switching back restores the draft effort.
        picker.Agent = picker.Agents.First(a => a.Choice.Llm == Catalog.ShellOnly);
        Assert.False(picker.SupportsEffort);
        picker.Agent = picker.Agents.First(a => a.Choice.Llm == "claude");
        Assert.True(picker.SupportsEffort);
        Assert.Equal("xhigh", picker.Effort);

        var asked = 0;
        var restarted = 0;
        var ok = await picker.ApplyAsync((next, _) =>
        {
            asked++;
            Assert.Equal("xhigh", next.Effort);
            return Task.FromResult(new PickerRestartAnswer(RestartChoice.Now, null));
        }, _ => restarted++);

        Assert.True(ok);
        Assert.Equal(1, asked);
        Assert.Equal(1, restarted);
        Assert.Equal("xhigh", tab.Effort);
        Assert.True(tab.IsChanged);
    });

    [Fact]
    public Task PickerDetectsExternalEffortChangeAsStale() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Effort = "low" }],
        });
        var tab = vm.Tabs[0];
        using var picker = new AgentModelPickerViewModel(tab);
        picker.Effort = "high";
        tab.Effort = "max";
        Assert.False(picker.IsCurrent);
        Assert.False(picker.CanApply);
        Assert.False(await picker.ApplyAsync((_, _) => Task.FromResult(new PickerRestartAnswer(RestartChoice.Now, null))));
        Assert.Equal("max", tab.Effort);
    });
}
