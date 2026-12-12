using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>
/// Claude's advisor (#303): one global setting under Settings → AI agents → Claude for every Claude tab and subtab, whatever the
/// account, migrated once from #180's per-project choices; #172's cost guard still decides per tab whether <c>--advisor</c> is sent.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AdvisorTests : IDisposable
{
    private const string OptOut = "CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1";
    private readonly string _root = Directory.CreateTempSubdirectory("bs-advisor-").FullName;

    public AdvisorTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() => TestFolder.Delete(_root);

    /// <summary>An old (#180) config: projects as (agent, advisor, subtab agents).</summary>
    private static string OldConfig(bool showAdvisor, params (string Llm, string? Advisor, string[] SubTabs)[] projects)
    {
        var tabs = new JsonArray();
        var i = 0;
        foreach (var (llm, advisor, subTabs) in projects)
        {
            var project = new JsonObject { ["Id"] = "p" + i, ["Name"] = "Project " + i, ["Directory"] = "/srv/p" + i++, ["Llm"] = llm, ["Model"] = "sonnet" };
            if (advisor is not null) project["Advisor"] = advisor;
            var children = new JsonArray();
            foreach (var sub in subTabs)
            {
                var child = new JsonObject { ["Id"] = "s" + i++, ["Name"] = "Sub", ["Llm"] = sub, ["Model"] = "haiku" };
                if (advisor is not null) child["Advisor"] = advisor; // #170 wrote the project's value into its subtabs too
                children.Add(child);
            }
            project["SubTabs"] = children;
            tabs.Add(project);
        }
        return new JsonObject { ["Tabs"] = tabs, ["ShowAdvisor"] = showAdvisor, ["ZoomPercent"] = 90 }.ToJsonString();
    }

    [Theory]
    [InlineData("off")]
    [InlineData("standard")]
    [InlineData("")]
    public void MigrationWithoutAnyChosenAdvisorIsOffEvenWithTheSwitchOn(string advisor)
    {
        var cfg = ConfigStore.Parse(OldConfig(true, ("claude", advisor, ["claude"]), ("claude", null, [])))!;
        Assert.Equal(AdvisorPolicy.Disabled, cfg.ClaudeAdvisor);
    }

    [Fact]
    public void MigrationTakesTheModelMostProjectsUseAndOpusOnATie()
    {
        Assert.Equal("opus", ConfigStore.Parse(OldConfig(false, ("claude", "opus", []), ("claude", "off", [])))!.ClaudeAdvisor);
        // Full ids count as their family; subtabs carried their project's value and do not count twice.
        Assert.Equal("fable", ConfigStore.Parse(OldConfig(false, ("claude", "claude-fable-5-2", []), ("claude", "fable", []),
            ("claude", "opus", ["claude", "claude", "claude"])))!.ClaudeAdvisor);
        Assert.Equal("opus", ConfigStore.Parse(OldConfig(false, ("claude", "fable", []), ("claude", "claude-opus-5-5", [])))!.ClaudeAdvisor);
    }

    [Fact]
    public void MigrationCountsOnlyValidAdvisorsThatCouldReachAClaudeLaunch()
    {
        // A codex project's leftover advisor never reached a launch; one with a Claude subtab did.
        Assert.Equal(AdvisorPolicy.Disabled, ConfigStore.Parse(OldConfig(false, ("codex", "fable", ["codex"])))!.ClaudeAdvisor);
        Assert.Equal("fable", ConfigStore.Parse(OldConfig(false, ("codex", "fable", ["claude"])))!.ClaudeAdvisor);
        // Values the cost guard always refused (not Opus/Fable, unsafe) are not a choice to migrate.
        Assert.Equal(AdvisorPolicy.Disabled, ConfigStore.Parse(OldConfig(false, ("claude", "sonnet", []), ("claude", "opus;rm -rf", [])))!.ClaudeAdvisor);
    }

    [Fact]
    public void MigrationChangesNothingElseAndHappensOnce()
    {
        var old = OldConfig(true, ("claude", "fable", ["claude", "codex"]), ("codex", null, []));
        var migrated = ConfigStore.Parse(old)!;
        Assert.Equal("fable", migrated.ClaudeAdvisor);
        Assert.All(TabGroups.All(migrated.Tabs), t => Assert.Null(t.Advisor));

        // The same file without the old keys, with the migrated value, reads exactly the same.
        var clean = JsonNode.Parse(old)!.AsObject();
        clean.Remove("ShowAdvisor");
        clean["ClaudeAdvisor"] = "fable";
        foreach (var project in clean["Tabs"]!.AsArray())
        {
            project!.AsObject().Remove("Advisor");
            foreach (var sub in project["SubTabs"]!.AsArray()) sub!.AsObject().Remove("Advisor");
        }
        Assert.Equal(Json(ConfigStore.Parse(clean.ToJsonString())!), Json(migrated));

        // Saved: the old keys are gone and the new one is written; the next read keeps it.
        ConfigStore.Save(migrated);
        var text = File.ReadAllText(ConfigStore.PathOnDisk);
        Assert.DoesNotContain("\"Advisor\"", text);
        Assert.DoesNotContain("ShowAdvisor", text);
        Assert.Contains("\"ClaudeAdvisor\": \"fable\"", text);
        Assert.Equal("fable", ConfigStore.Load().ClaudeAdvisor);

        // A config that already has the setting is never migrated again, whatever old values it still holds.
        var stale = JsonNode.Parse(old)!.AsObject();
        stale["ClaudeAdvisor"] = "off";
        Assert.Equal(AdvisorPolicy.Disabled, ConfigStore.Parse(stale.ToJsonString())!.ClaudeAdvisor);
    }

    [Theory]
    [InlineData(null, "off")]
    [InlineData("Opus", "opus")]
    [InlineData(" fable ", "fable")]
    [InlineData("claude-opus-5-5", "off")]
    [InlineData("sonnet", "off")]
    [InlineData("opus;rm -rf", "off")]
    public void HandEditedSettingsNormalizeToOffOpusOrFable(string? value, string expected)
    {
        Assert.Equal(expected, AdvisorPolicy.NormalizeSetting(value));
        var json = new JsonObject { ["ClaudeAdvisor"] = value, ["Tabs"] = new JsonArray() }.ToJsonString();
        Assert.Equal(expected, ConfigStore.Parse(json)!.ClaudeAdvisor);
    }

    /// <summary>Two Claude accounts, Claude projects and subtabs on different models, and a codex subtab.</summary>
    private static MainViewModel SeveralAccounts(string advisor) => new(new AppConfig
    {
        ClaudeAdvisor = advisor,
        Accounts = [new() { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
        Tabs =
        [
            new() { Id = "a", Name = "Alpha", Directory = "/srv/alpha", Llm = "claude", Model = "claude-sonnet-5-5", SubTabs =
            [
                new() { Id = "a1", Name = "Alpha haiku", Llm = "claude", Model = "claude-haiku-5-5", Account = "claude-work" },
                new() { Id = "a2", Name = "Alpha opus", Llm = "claude", Model = "claude-opus-5-5" },
                new() { Id = "a3", Name = "Alpha codex", Llm = "codex" },
            ] },
            new() { Id = "b", Name = "Beta", Directory = "/srv/beta", Llm = "claude", Model = Catalog.StandardModel, Account = "claude-work", SubTabs =
            [
                new() { Id = "b1", Name = "Beta sonnet", Llm = "claude", Model = "sonnet", Account = "claude-work" },
                new() { Id = "b2", Name = "Beta custom", Llm = "claude", Model = "my-own-model" },
            ] },
        ],
    });

    [Theory]
    [InlineData("opus")]
    [InlineData("fable")]
    public void EveryClaudeTabGetsTheGlobalAdvisorWhateverTheAccountWhenItsModelAllowsIt(string advisor)
    {
        var vm = SeveralAccounts(advisor);
        var sent = new[] { "Alpha", "Alpha haiku", "Beta sonnet" };
        var track = new TabTrack("/s/lib.sh", "/s", "tab1");
        foreach (var tab in vm.Tabs)
        {
            var launch = tab.ToConfig(forLaunch: true);
            Assert.Equal(tab.Llm == "claude" ? advisor : null, launch.Advisor);
            var expected = sent.Contains(tab.Name);
            // The save-and-close turn passes no --advisor of its own (the conversation keeps the running one), only the opt-out rule.
            if (tab.Llm == "claude") Assert.Equal(!expected, Launcher.SaveAndCloseScript(launch, "token").Contains(OptOut));
            var commands = new List<string> { Launcher.TabScript(launch), Launcher.TabScript(launch, track: track), Launcher.RestartScript(launch, track, resume: true) };
            launch.Orkester = launch.NonInteractive = true; // Run once
            commands.Add(Launcher.TabScript(launch, track: track));
            foreach (var command in commands)
            {
                Assert.Equal(expected, command.Contains($"--advisor '{advisor}'") || command.Contains($"--advisor '\\''{advisor}'\\''"));
                Assert.Equal(expected, command.Contains("--advisor"));
                Assert.Equal(tab.Llm == "claude" && !expected, command.Contains(OptOut));
                Assert.DoesNotContain(';', command);
            }
        }
    }

    [Fact]
    public void OffKeepsTheOptOutForEveryClaudeTabAndNothingIsSavedPerTab()
    {
        var vm = SeveralAccounts(AdvisorPolicy.Disabled);
        foreach (var tab in vm.Tabs.Where(t => t.Llm == "claude"))
        {
            var script = Launcher.TabScript(tab.ToConfig(forLaunch: true));
            Assert.Contains(OptOut, script);
            Assert.DoesNotContain("--advisor", script);
        }
        Assert.DoesNotContain("CLAUDE_CODE_DISABLE_ADVISOR_TOOL", Launcher.TabScript(vm.Tabs.Single(t => t.Llm == "codex").ToConfig(forLaunch: true)));
        vm.ClaudeAdvisorOn = true;
        Assert.All(vm.Tabs, t => Assert.Null(t.ToConfig(forLaunch: false).Advisor));
        Assert.DoesNotContain("\"Advisor\"", File.ReadAllText(ConfigStore.PathOnDisk));
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", "opus", true)]
    [InlineData("haiku", "fable", true)]
    [InlineData("claude-opus-5-5", "opus", false)]
    [InlineData("claude-fable-5-2", "fable", false)]
    [InlineData(Catalog.StandardModel, "opus", false)]
    [InlineData("my-own-model", "fable", false)]
    public void TheCostGuardStillDecidesPerTab(string model, string advisor, bool sent)
    {
        var vm = new MainViewModel(new AppConfig { ClaudeAdvisor = advisor, Tabs = [new() { Llm = "claude", Model = model }] });
        var script = Launcher.TabScript(vm.Tabs[0].ToConfig(forLaunch: true));
        Assert.Equal(sent, script.Contains("--advisor"));
        Assert.Equal(!sent, script.Contains(OptOut));
    }

    [Fact]
    public void TheSettingSavesAtOnceAndRemembersTheModelWhileOff()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Llm = "claude", Model = "sonnet" }] });
        Assert.False(vm.ClaudeAdvisorOn);
        Assert.Equal("opus", vm.SelectedClaudeAdvisorModel.Id);
        Assert.Equal(["Opus", "Fable"], vm.ClaudeAdvisorModels.Select(m => m.Label));

        vm.SelectedClaudeAdvisorModel = vm.ClaudeAdvisorModels.Single(m => m.Id == "fable"); // while off: nothing is turned on
        Assert.False(vm.ClaudeAdvisorOn);
        vm.ClaudeAdvisorOn = true;
        Assert.Equal("fable", ConfigStore.Load().ClaudeAdvisor);
        vm.SelectedClaudeAdvisorModel = vm.ClaudeAdvisorModels.Single(m => m.Id == "opus");
        Assert.Equal("opus", ConfigStore.Load().ClaudeAdvisor);
        vm.ClaudeAdvisorOn = false;
        Assert.Equal(AdvisorPolicy.Disabled, ConfigStore.Load().ClaudeAdvisor);
        Assert.Equal("opus", vm.SelectedClaudeAdvisorModel.Id);

        var reloaded = new MainViewModel(ConfigStore.Load());
        Assert.False(reloaded.ClaudeAdvisorOn);
    }

    [Fact]
    public void ChangingTheSettingMarksRunningClaudeTabsWhoseLaunchWouldDiffer()
    {
        var vm = SeveralAccounts(AdvisorPolicy.Disabled);
        foreach (var tab in vm.Tabs)
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null);
        }
        Assert.DoesNotContain(vm.Tabs, t => t.IsChanged);
        var alpha = vm.Tabs.Single(t => t.Name == "Alpha");
        var raised = new List<string?>();
        ((INotifyPropertyChanged)alpha).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.ClaudeAdvisorOn = true;
        Assert.Contains(nameof(TabViewModel.IsChanged), raised);
        // Only the tabs that would now get --advisor; an Opus, Standard or custom model tab and the codex tab restart the same.
        Assert.Equal(["Alpha", "Alpha haiku", "Beta sonnet"], vm.Tabs.Where(t => t.IsChanged).Select(t => t.Name));

        vm.SelectedClaudeAdvisorModel = vm.ClaudeAdvisorModels.Single(m => m.Id == "fable");
        alpha.LaunchedAs = alpha.ToConfig(forLaunch: true); // restarted with Fable
        Assert.False(alpha.IsChanged);
        vm.SelectedClaudeAdvisorModel = vm.ClaudeAdvisorModels.Single(m => m.Id == "opus");
        Assert.True(alpha.IsChanged);

        vm.ClaudeAdvisorOn = false;
        Assert.Equal(["Alpha"], vm.Tabs.Where(t => t.IsChanged).Select(t => t.Name)); // still runs with Fable
    }

    [Fact]
    public void ARunningLegacyStandardTabNeedsARestartToBecomeExplicitlyOff()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Llm = "claude", Model = "sonnet" }] });
        var tab = vm.Tabs[0];
        tab.LaunchedAs = new() { Llm = "claude", Model = "sonnet", Advisor = "standard" };
        tab.SetState(TabState.Running, null);
        Assert.True(tab.IsChanged);
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        Assert.False(tab.IsChanged);
    }

    [Fact]
    public void AnotherInstancesChangeIsTakenOverAndMarksRunningTabs()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Llm = "claude", Model = "sonnet" }] });
        vm.Save();
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null);

        var other = ConfigStore.Load();
        other.ClaudeAdvisor = "fable";
        ConfigStore.Save(other);
        vm.Save();

        Assert.True(vm.ClaudeAdvisorOn);
        Assert.Equal("fable", vm.SelectedClaudeAdvisorModel.Id);
        Assert.True(tab.IsChanged);
        Assert.Equal("fable", ConfigStore.Load().ClaudeAdvisor);
    }

    [Fact]
    public void TheMainPageHasNoAdvisorAndClaudesSettingsPageHasTheSetting() => UiSession.Run(() =>
    {
        using var language = TestLanguage.Use("sv");
        var vm = SeveralAccounts(AdvisorPolicy.Disabled);
        var main = new MainWindow(vm) { Width = 1200, Height = 700 };
        main.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<ToggleSwitch>(), t => t.IsEffectivelyVisible);
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == Loc.Get("advisor.label"));
        }
        finally { main.Close(); }

        vm.ShowSampleAgents();
        var settings = new SettingsWindow(vm) { Width = 920, Height = 700, SelectedTabIndex = 4, SelectedAgentCli = "claude" };
        settings.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var box = Assert.Single(settings.GetVisualDescendants().OfType<CheckBox>(), c => c.IsEffectivelyVisible && Equals(c.Content, Loc.Get("advisor.setting.on")));
            var models = Assert.Single(settings.GetVisualDescendants().OfType<ComboBox>(), c => c.IsEffectivelyVisible && c.ItemsSource == vm.ClaudeAdvisorModels);
            Assert.False(models.IsEnabled);
            Assert.Contains(settings.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == Loc.Get("advisor.setting.rule"));
            box.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(models.IsEnabled);
            Assert.Equal("opus", ConfigStore.Load().ClaudeAdvisor);

            settings.SelectedAgentCli = "codex"; // only Claude's page has it
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(settings.GetVisualDescendants().OfType<CheckBox>(), c => c.IsEffectivelyVisible && Equals(c.Content, Loc.Get("advisor.setting.on")));
        }
        finally { settings.Close(); }
    });

    [LinuxTheory]
    [InlineData("off", "sonnet", "1")]
    [InlineData("opus", "opus", "1")]
    [InlineData("opus", "sonnet", "unset")]
    public async Task OptOutReachesTheCliThroughAShellAliasAndDoesNotLeakToTheShell(string advisor, string model, string expected)
    {
        if (OperatingSystem.IsWindows()) return; // The generated bash command runs in Linux/WSL.
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, WorkingDirectory = _root,
        };
        TestShell.Configure(psi, _root);
        psi.Environment.Remove("CLAUDE_CODE_DISABLE_ADVISOR_TOOL");
        var command = Launcher.TabScript(new TabConfig { Directory = _root, Llm = "claude", Model = model, Advisor = advisor });
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("shopt -s expand_aliases\nfake_claude() { printf 'cli=%s\\n' \"${CLAUDE_CODE_DISABLE_ADVISOR_TOOL-unset}\"; }\nalias claude=fake_claude\n(\n"
            + command + "\n)\nprintf 'shell=%s\\n' \"${CLAUDE_CODE_DISABLE_ADVISOR_TOOL-unset}\"\n");
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(process.ExitCode == 0, await stderr);
            Assert.Equal($"cli={expected}\nshell=unset\n", await stdout);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private static string Json(AppConfig cfg) => System.Text.Json.JsonSerializer.Serialize(cfg, ConfigJsonContext.Default.AppConfig);
}
