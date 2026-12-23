using System.Diagnostics;
using BoosterAI;
using Xunit;

/// <summary>Several accounts per agent and the account choice per tab (#186).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AccountTests : IDisposable
{
    private static readonly TabTrack Track = new("/s/tab-lib.sh", "/s", "tab1");
    private static readonly AgentAccount Work = new() { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" };
    private static readonly AgentAccount CodexWork = new() { Id = "codex-work", Agent = "codex", Name = "Work", Directory = "~/.codex-work" };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-accounts-" + Guid.NewGuid().ToString("N"));

    public AccountTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        TestShell.StopLeftovers(_root);
        TestFolder.Delete(_root);
    }

    private static TabConfig Tab(string llm, string account, string? dir, string directory = "~/proj") =>
        new() { Name = "Atlas", Llm = llm, Directory = directory, Account = account, AccountDirectory = dir };

    [Theory]
    [InlineData("claude", "CLAUDE_CONFIG_DIR", "~/.claude-work", "~/'.claude-work'")]
    [InlineData("codex", "CODEX_HOME", "~/.codex-work", "~/'.codex-work'")]
    [InlineData("claude", "CLAUDE_CONFIG_DIR", "/srv/it's here", @"'/srv/it'\''s here'")]
    [InlineData("codex", "CODEX_HOME", "~/my \"codex\" home", @"~/'my '$'\x22''codex'$'\x22'' home'")]
    public void LinuxAndWslTabsExportTheChosenAccountBeforeTheCli(string llm, string variable, string dir, string quoted)
    {
        var tab = Tab(llm, llm + "-work", dir);
        var export = $"export {variable}={quoted} && bs_acct={variable} && mkdir -p {quoted} && cd ~/'proj' && ";
        foreach (var track in new TabTrack?[] { null, Track })
        {
            // Linux: the script the terminal runs with bash -lic.
            var linux = Launcher.TabScript(tab, null, track);
            Assert.Contains(export, linux);
            Assert.DoesNotContain(';', linux);
            Assert.DoesNotContain('"', linux);
            // Windows: the same through wsl.exe, after the directory is mapped (here it already is a Linux path).
            var wsl = Launcher.WindowsTerminalArgs([tab], "Ubuntu", tracks: [track])[^5];
            Assert.Contains(export, wsl);
            Assert.DoesNotContain('"', wsl);
        }
        // Both branches of a tracked start (with and without tab-lib.sh) export it.
        var tracked = Launcher.TabScript(tab, null, Track);
        Assert.Equal(2, tracked.Split(export).Length - 1);
        foreach (var call in Launcher.LinuxCommands([tab], "gnome-terminal", null, [Track], 0))
            Assert.Contains(Launcher.Quote(tracked), string.Join(' ', call.Args));
    }

    [Fact]
    public void WindowsDirectoriesAreMappedAndTheAccountIsKept()
    {
        var tab = Tab("claude", "claude-work", "~/.claude-work", @"C:\Work\atlas");
        var wsl = Launcher.WindowsTerminalArgs([tab], "Ubuntu", tracks: [Track])[^5];
        Assert.Contains("export CLAUDE_CONFIG_DIR=~/'.claude-work' && bs_acct=CLAUDE_CONFIG_DIR && mkdir -p ~/'.claude-work' && cd '/mnt/c/Work/atlas' && ", wsl);
    }

    [Fact]
    public void TheDefaultAccountStartsExactlyAsBefore()
    {
        foreach (var llm in Catalog.Llms)
        {
            var before = new TabConfig { Name = "Atlas", Llm = llm, Directory = "~/proj", Orkester = true };
            var chosen = Tab(llm, "", null);
            chosen.Orkester = true;
            foreach (var track in new TabTrack?[] { null, Track })
            {
                Assert.Equal(Launcher.TabScript(before, null, track), Launcher.TabScript(chosen, null, track));
                Assert.DoesNotContain("bs_acct", Launcher.TabScript(chosen, null, track));
                Assert.DoesNotContain("CLAUDE_CONFIG_DIR", Launcher.TabScript(chosen, null, track));
                Assert.DoesNotContain("CODEX_HOME=", Launcher.TabScript(chosen, null, track));
            }
            Assert.Equal(Launcher.WindowsTerminalArgs([before], "Ubuntu", tracks: [Track]), Launcher.WindowsTerminalArgs([chosen], "Ubuntu", tracks: [Track]));
        }
    }

    [Fact]
    public void AgentsWithoutAConfigDirectoryVariableOnlyHaveTheDefaultAccount()
    {
        foreach (var llm in Catalog.Llms)
            Assert.Equal(llm is "claude" or "codex", Accounts.Supports(llm));
        // A stray id on such an agent never exports anything and never blocks the launch.
        var agy = Tab("agy", "claude-work", null);
        Assert.False(Accounts.IsMissing(agy));
        Assert.Equal("", Launcher.Validate([agy]));
        Assert.DoesNotContain("export", Launcher.TabScript(agy, null, Track));
        var cfg = new AppConfig { Accounts = [Work] };
        Assert.Empty(Accounts.For(cfg, "agy"));
        Assert.Null(Accounts.DirectoryFor(cfg, agy));
    }

    [Fact]
    public void AMissingOrForeignAccountIsRefusedInsteadOfUsingTheDefaultLogin()
    {
        var cfg = new AppConfig { Accounts = [Work, CodexWork] };
        var gone = new TabConfig { Name = "Atlas", Llm = "claude", Account = "claude-gone" };
        var foreign = new TabConfig { Name = "Atlas", Llm = "claude", Account = "codex-work" };
        var fine = new TabConfig { Name = "Atlas", Llm = "claude", Account = "claude-work" };
        Accounts.Resolve(cfg, [gone, foreign, fine]);
        Assert.Contains("Atlas", Launcher.Validate([gone]));
        Assert.NotEqual("", Launcher.Validate([foreign]));
        Assert.Equal("", Launcher.Validate([fine]));
        Assert.Equal("~/.claude-work", fine.AccountDirectory);
        Assert.NotEqual("", Launcher.Validate([Tab("claude", "x", "relative/dir")]));
        Assert.NotEqual("", Launcher.Validate([Tab("claude", "x", "~/a;b")]));
    }

    [Fact]
    public void AnInPlaceRestartSwitchesAccountsInTheTabsShell()
    {
        var work = Launcher.RestartScript(Tab("claude", "claude-work", "~/.claude-work"), Track, resume: false);
        Assert.Contains(Accounts.ResetCommand + " && export CLAUDE_CONFIG_DIR=~/'.claude-work' && bs_acct=CLAUDE_CONFIG_DIR && mkdir -p ~/'.claude-work' && (bs_cli", work);
        // Back to the default account: only the variable BoosterAI exported is taken back.
        var standard = Launcher.RestartScript(Tab("claude", "", null), Track, resume: false);
        Assert.Contains(Accounts.ResetCommand + " && (bs_cli", standard);
        Assert.DoesNotContain("export", standard);
        Assert.Contains(Accounts.ResetCommand + " && (bs_cli", Launcher.RestartScript(Tab(Catalog.ShellOnly, "", null), Track, resume: false));
        // Conversations live in the account's directory: another account never resumes.
        Assert.False(Launcher.CanResume(Tab("claude", "", null), Tab("claude", "claude-work", "~/.claude-work")));
        Assert.True(Launcher.CanResume(Tab("claude", "claude-work", "~/.claude-work"), Tab("claude", "claude-work", "~/.claude-work")));
    }

    [LinuxFact]
    public void TheExportedVariableReachesTheAgentAndARestartTakesItBack()
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = Tab("codex", "codex-work", "~/.codex-work");
        var script = Accounts.ExportCommand(tab) + "printenv CODEX_HOME && test -d ~/.codex-work && "
            + Accounts.ResetCommand + " && { printenv CODEX_HOME || echo unset\n}";
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        var home = TestShell.Configure(start, _root);
        using var p = Process.Start(start)!;
        try
        {
            var output = p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(10000));
            Assert.Equal($"{home}/.codex-work\nunset\n", output);
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.WaitForExit();
        }
    }

    [Fact]
    public void DefaultAccountLoginUsesTheAgentsOwnDirectory()
    {
        Assert.StartsWith("unset CLAUDE_CONFIG_DIR && cd ~ && printf '%s\\n' 'BoosterAI: Privat (~/.claude)' && bs_rc=0 && claude auth login || bs_rc=$? && ",
            Accounts.DefaultLoginScript("claude", "Privat"));
        Assert.StartsWith("unset CODEX_HOME && ", Accounts.DefaultLoginScript("codex", "Standard"));
        Assert.Contains(" && bs_rc=0 && codex login || bs_rc=$? && ", Accounts.DefaultLoginScript("codex", "Standard"));
        Assert.EndsWith(" || exit 0 && printf '\\n' && exec bash", Accounts.DefaultLoginScript("codex", "Standard"));
        Assert.DoesNotContain(';', Accounts.DefaultLoginScript("claude", "a;b \"c\""));
        Assert.DoesNotContain('"', Accounts.DefaultLoginScript("claude", "a;b \"c\""));
        Assert.Throws<ArgumentException>(() => Accounts.DefaultLoginScript("aider", "x"));
    }

    [Fact]
    public void LoginRunsTheAgentsLoginWithTheAccountsVariable()
    {
        Assert.StartsWith("export CLAUDE_CONFIG_DIR=~/'.claude-work' && mkdir -p ~/'.claude-work' && cd ~ && printf '%s\\n' 'BoosterAI: Work (CLAUDE_CONFIG_DIR=~/.claude-work)' && bs_rc=0 && claude auth login || bs_rc=$? && ",
            Accounts.LoginScript(Work));
        Assert.Contains("export CODEX_HOME=~/'.codex-work' && ", Accounts.LoginScript(CodexWork));
        Assert.Contains(" && bs_rc=0 && codex login || bs_rc=$? && ", Accounts.LoginScript(CodexWork));
        Assert.DoesNotContain(';', Accounts.LoginScript(new AgentAccount { Agent = "claude", Name = "a;b \"c\"", Directory = "~/.x" }));
        Assert.DoesNotContain('"', Accounts.LoginScript(new AgentAccount { Agent = "claude", Name = "a;b \"c\"", Directory = "~/.x" }));
    }

    [Fact]
    public void LoginScriptsWriteTheMarkerAndHaveNoSemicolonOrQuote()
    {
        var tricky = new AgentAccount { Agent = "codex", Name = "a;b \"c\"", Directory = "~/.x" };
        foreach (var script in new[] { Accounts.LoginScript(tricky, "/tmp/s;x/login/a.done"), Accounts.DefaultLoginScript("claude", "a;b", "/tmp/s/login/a.done"),
            Accounts.LoginScript(Work), Accounts.DefaultLoginScript("codex", "Standard") })
        {
            Assert.DoesNotContain(';', script);
            Assert.DoesNotContain('"', script);
            Assert.DoesNotContain('\n', script);
        }
        Assert.Contains("printf '%s\\n' $bs_rc > '/tmp/s'$'\\x3b''x/login/a.done' 2>/dev/null || true && ", Accounts.LoginScript(tricky, "/tmp/s;x/login/a.done"));
        Assert.DoesNotContain("$bs_rc >", Accounts.LoginScript(Work));
    }

    private sealed record LoginRun(string Output, int Code, double Seconds, string? Marker);

    /// <summary>
    /// Runs a generated login script in bash with a stub agent that exits <paramref name="agentCode"/>. Stdin is a pipe that
    /// stays open (a countdown that runs out) unless <paramref name="stdin"/> feeds keys and shell commands.
    /// </summary>
    private async Task<LoginRun> RunLogin(Func<string, string> script, string agent, int agentCode, string? stdin)
    {
        var root = Path.Combine(_root, "run-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(bin);
        var stub = Path.Combine(bin, agent);
        File.WriteAllText(stub, $"#!/bin/sh\nprintf 'stub {agent} %s\\n' \"$*\"\nexit {agentCode}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var marker = Path.Combine(root, "login", "m.done");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        TestShell.Configure(start, root, bin, blockAgents: false);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script(marker));
        using var p = new Process { StartInfo = start };
        var watch = Stopwatch.StartNew();
        try
        {
            p.Start();
            var output = p.StandardOutput.ReadToEndAsync();
            if (stdin is not null) { await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close(); }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await p.WaitForExitAsync(timeout.Token);
            return new LoginRun(await output, p.ExitCode, watch.Elapsed.TotalSeconds, File.Exists(marker) ? File.ReadAllText(marker).Trim() : null);
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.WaitForExit();
            TestShell.StopLeftovers(root);
        }
    }

    public static TheoryData<string, bool> LoginKinds => new() { { "claude", false }, { "codex", false }, { "claude", true }, { "codex", true } };

    private static Func<string, string> Script(string agent, bool isDefault) => marker => isDefault
        ? Accounts.DefaultLoginScript(agent, "Privat", marker)
        : Accounts.LoginScript(new AgentAccount { Agent = agent, Name = "Jobb", Directory = "~/.acct-" + agent }, marker);

    [LinuxTheory]
    [MemberData(nameof(LoginKinds))]
    public async Task SuccessfulLoginConfirmsCountsDownAndClosesTheTab(string agent, bool isDefault)
    {
        if (!OperatingSystem.IsLinux()) return; // bash stubs with Unix file modes (#321)
        // Stdin stays open and silent: the countdown runs out and the shell exits by itself (the tab closes).
        var run = await RunLogin(Script(agent, isDefault), agent, 0, stdin: null);
        Assert.Equal(0, run.Code);
        Assert.Contains($"stub {agent} ", run.Output);
        Assert.Contains(Loc.Get("account.login.done"), run.Output);
        Assert.InRange(run.Seconds, 4.5, 20);
        Assert.Equal("0", run.Marker);
    }

    [LinuxTheory]
    [MemberData(nameof(LoginKinds))]
    public async Task AKeyDuringTheCountdownKeepsTheShell(string agent, bool isDefault)
    {
        if (!OperatingSystem.IsLinux()) return; // bash stubs with Unix file modes (#321)
        var run = await RunLogin(Script(agent, isDefault), agent, 0, stdin: "x" + "echo SHELL_KEPT_$((40+2))\nexit 7\n");
        Assert.Contains("SHELL_KEPT_42", run.Output);
        Assert.Equal(7, run.Code);
        Assert.Equal("0", run.Marker);
    }

    [LinuxTheory]
    [MemberData(nameof(LoginKinds))]
    public async Task FailedLoginKeepsTheShellAndExplainsWhatToDo(string agent, bool isDefault)
    {
        if (!OperatingSystem.IsLinux()) return; // bash stubs with Unix file modes (#321)
        var run = await RunLogin(Script(agent, isDefault), agent, 1, stdin: "echo SHELL_KEPT\nexit 7\n");
        Assert.Contains("SHELL_KEPT", run.Output);
        Assert.Equal(7, run.Code);
        Assert.Contains(Loc.Format("account.login.failed", Accounts.LoginCommand(agent)), run.Output);
        Assert.DoesNotContain(Loc.Get("account.login.done"), run.Output);
        Assert.True(run.Seconds < 4, "a failed login does not count down");
        Assert.Equal("1", run.Marker);
    }

    [LinuxFact]
    public async Task LoginExitCodeIsReportedAsIs()
    {
        if (!OperatingSystem.IsLinux()) return; // bash stubs with Unix file modes (#321)
        var run = await RunLogin(Script("claude", false), "claude", 42, stdin: "exit 0\n");
        Assert.Equal("42", run.Marker);
    }

    [Fact]
    public async Task FinishedLoginRechecksTheAccountAndSaysSoInTheStatusLine()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [Work] }) { LoginPoll = TimeSpan.FromMilliseconds(20) };
        var checks = new List<(string Llm, string? Directory)>();
        vm.CheckAccountLogin = (_, llm, dir) => { checks.Add((llm, dir)); return Task.FromResult(new AccountLoginStatus(LoginState.LoggedIn, "namn@example.com")); };
        var marker = Path.Combine(_root, "m1.done");
        var watch = vm.WatchLoginAsync("claude", "Jobb", Work, marker);
        await Task.Delay(100);
        Assert.False(watch.IsCompleted);
        Assert.Empty(checks);
        File.WriteAllText(marker, "0\n");
        await watch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([("claude", "~/.claude-work")], checks);
        Assert.False(File.Exists(marker));
        Assert.Equal(Loc.Format("account.login.result", "Jobb", Loc.Display("llm", "claude"), Loc.Format("account.status.as", "namn@example.com")), vm.Status);
        Assert.Equal(LoginState.LoggedIn, vm.Setup.Agents.Single(a => a.Cli == "claude").Accounts!.Rows[1].Status.State);

        // The default account (directory null) and a failed login: re-checked too, the line says it did not finish.
        var marker2 = Path.Combine(_root, "m2.done");
        File.WriteAllText(marker2, "1\n");
        await vm.WatchLoginAsync("codex", "Standard", null, marker2);
        Assert.Equal(("codex", null), checks[^1]);
        Assert.Equal(Loc.Format("account.login.result.failed", "Standard", Loc.Display("llm", "codex"), 1), vm.Status);
    }

    [Fact]
    public void LoginTabGetsAMarkerPathOnlyWhenBoosterAiWatches()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [Work] }) { AccountStatusEnabled = true, LoginWatchLimit = TimeSpan.Zero };
        var name = Loc.Format("account.login.tab", "Jobb-marker");
        vm.LoginDefaultAccount("claude", "Jobb-marker");
        var script = Assert.Single(TestTerminal.For(name)).Tabs.Single().Script!;
        // The marker lives in the session root; on Windows the script gets its WSL path (#321).
        var dir = Path.Combine(TabSession.DefaultRoot, "login");
        Assert.Contains(" > '" + (OperatingSystem.IsWindows() ? PathMapping.ToWslPath(dir) : dir) + "/", script);
        Assert.Contains(".done' 2>/dev/null", script);
        Assert.DoesNotContain(';', script);
    }

    [Fact]
    public async Task LoginWatchGivesUpQuietlyWhenTheTabNeverFinishes()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [Work] }) { LoginPoll = TimeSpan.FromMilliseconds(10), LoginWatchLimit = TimeSpan.FromMilliseconds(80) };
        var before = vm.Status;
        await vm.WatchLoginAsync("claude", "Jobb", Work, Path.Combine(_root, "never.done")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(before, vm.Status);
    }

    [Fact]
    public void NewAccountsGetTheirOwnStableDirectory()
    {
        var first = Accounts.Create([], "claude", "  Jobb Åsa ");
        Assert.Equal(new AgentAccount { Id = "claude-jobb-asa", Agent = "claude", Name = "Jobb Åsa", Directory = "~/.claude-jobb-asa" }, first);
        var second = Accounts.Create([first], "claude", "jobb åsa");
        Assert.Equal("~/.claude-jobb-asa-2", second.Directory);
        Assert.Equal("~/.codex-account", Accounts.Create([], "codex", "!!!").Directory);
        Assert.Throws<ArgumentException>(() => Accounts.Create([], "agy", "Work"));
        Assert.True(Accounts.IsValidDirectory(first.Directory));
    }

    [Fact]
    public void OldConfigsLoadWithTheDefaultAccountAndLaunchDirectoriesAreNotSaved()
    {
        var old = ConfigStore.Parse("""{ "Tabs": [ { "Name": "Atlas", "Llm": "claude" } ] }""")!;
        Assert.Empty(old.Accounts);
        Assert.Equal("", old.Tabs[0].Account);

        var vm = new MainViewModel(new AppConfig { Accounts = [Work], Tabs = [new() { Name = "Atlas", Llm = "claude", Account = "claude-work" }] });
        Assert.Equal("~/.claude-work", vm.Tabs[0].ToConfig(forLaunch: true).AccountDirectory);
        vm.Save();
        var saved = File.ReadAllText(ConfigStore.PathOnDisk);
        Assert.DoesNotContain("AccountDirectory", saved);
        var loaded = ConfigStore.Load();
        Assert.Equal([Work], loaded.Accounts);
        Assert.Equal("claude-work", loaded.Tabs[0].Account);
    }

    [Fact]
    public void TheRowChoosesAndShowsItsAccount()
    {
        var vm = new MainViewModel(new AppConfig
        {
            Accounts = [Work],
            Tabs = [new() { Name = "Atlas", Llm = "claude" }, new() { Name = "Borg", Llm = "agy" }, new() { Name = "Ceres", Llm = "codex" }],
        });
        var (atlas, borg, ceres) = (vm.Tabs[0], vm.Tabs[1], vm.Tabs[2]);
        Assert.Equal(["", "claude-work"], atlas.AgentChoices.Where(c => c.Llm == "claude").Select(c => c.AccountId));
        Assert.All(atlas.AgentChoices.Where(c => c.Llm != "claude"), c => Assert.False(c.ShowAccount));
        Assert.False(atlas.HasAccount);

        atlas.SelectedAgentChoice = atlas.AgentChoices.Single(c => c.AccountId == "claude-work");
        Assert.Equal("claude-work", atlas.Account);
        Assert.Equal("Work", atlas.AccountLabel);
        Assert.Contains("(Work)", atlas.PeekHeader);
        // A subtab starts with its project's account and keeps its own choice.
        var child = vm.AddSubTab(atlas);
        Assert.Equal("claude-work", child.Account);
        child.Account = "";
        Assert.Equal("claude-work", atlas.Account);

        // A running tab whose account changed shows it and restarts fresh.
        atlas.LaunchedAs = atlas.ToConfig(forLaunch: true);
        atlas.SetState(TabState.Running, null, activity: BoosterAI.Activity.Idle);
        Assert.False(atlas.IsChanged);
        atlas.Account = "";
        Assert.True(atlas.IsChanged);
        Assert.False(atlas.RestartResumes);

        // Another agent cannot keep a claude account.
        atlas.Account = "claude-work";
        atlas.Llm = "codex";
        Assert.Equal("", atlas.Account);
    }

    [Fact]
    public void TheAgentBoxListsOneEntryPerAgentAndAccountGroupedPerAgent()
    {
        var previous = Loc.Language;
        Loc.Use("sv");
        try
        {
            var lab = new AgentAccount { Id = "claude-lab", Agent = "claude", Name = "Lab", Directory = "~/.claude-lab" };
            var cfg = new AppConfig { Accounts = [Work, CodexWork, lab], Tabs = [new() { Name = "Atlas", Llm = "codex" }] };
            var atlas = new MainViewModel(cfg).Tabs.Single();
            var choices = atlas.AgentChoices;
            // Catalog order of the agents, each agent's default account first, then its accounts in Settings order.
            Assert.Equal(
                ["claude:", "claude:claude-work", "claude:claude-lab", "codex:", "codex:codex-work"],
                choices.Where(c => c.ShowAccount).Select(c => c.Llm + ":" + c.AccountId));
            Assert.Equal(atlas.Llms, choices.Select(c => c.Llm).Distinct());
            Assert.Equal(["Standard", "Work", "Lab"], choices.Where(c => c.Llm == "claude").Select(c => c.AccountName));
            // An agent with only its default account has one entry and no account label.
            var agy = Assert.Single(choices, c => c.Llm == "agy");
            Assert.False(agy.ShowAccount);
            Assert.Equal("agy", agy.Name);
            Assert.Null(agy.Tip);
            // The screen reader reads the agent with its account, the tooltip names the account and its directory.
            var work = choices.Single(c => c.AccountId == "claude-work");
            Assert.Equal("claude, konto Work", work.Name);
            Assert.Equal("claude, konto Work", work.ToString());
            Assert.Equal("Konto: Work\nKatalog: ~/.claude-work", work.Tip);
            Assert.Equal("Konto: Standard\nKatalog: ~/.claude", choices.First(c => c.Llm == "claude").Tip);

            // The default account shows its own name (#192) once it has one.
            Assert.True(Accounts.SetDefaultName(cfg, "claude", "Privat"));
            atlas.AccountsChanged();
            Assert.Equal("claude, konto Privat", atlas.AgentChoices.First().Name);
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void ChoosingAnEntrySetsTheAgentAndTheAccount()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [Work, CodexWork], Tabs = [new() { Name = "Atlas", Llm = "agy" }] });
        var atlas = vm.Tabs.Single();
        Assert.Equal(new AgentChoice("agy", "", "", false, null) { GroupStart = true, Divider = true, TabCount = 1 }, atlas.SelectedAgentChoice); // #326: the roster's header and tab count; #327: a divider above it

        atlas.SelectedAgentChoice = atlas.AgentChoices.Single(c => c.AccountId == "claude-work");
        Assert.Equal(("claude", "claude-work"), (atlas.Llm, atlas.Account));
        Assert.Equal("claude-work", atlas.SelectedAgentChoice!.AccountId);

        // Another agent's account: the agent changes and the account is that agent's.
        atlas.SelectedAgentChoice = atlas.AgentChoices.Single(c => c.AccountId == "codex-work");
        Assert.Equal(("codex", "codex-work"), (atlas.Llm, atlas.Account));
        // The same agent's default account.
        atlas.SelectedAgentChoice = atlas.AgentChoices.Single(c => c.Llm == "codex" && c.AccountId == "");
        Assert.Equal(("codex", ""), (atlas.Llm, atlas.Account));
        // An agent without accounts.
        atlas.Account = "codex-work";
        atlas.SelectedAgentChoice = atlas.AgentChoices.Single(c => c.Llm == "agy");
        Assert.Equal(("agy", ""), (atlas.Llm, atlas.Account));
        // A cleared selection (the box replacing its items) changes nothing.
        atlas.SelectedAgentChoice = null;
        Assert.Equal("agy", atlas.Llm);
        // Changing the agent directly keeps working and selects that agent's default entry.
        atlas.Llm = "claude";
        Assert.Equal(("claude", "", true), (atlas.SelectedAgentChoice!.Llm, atlas.SelectedAgentChoice.AccountId, atlas.SelectedAgentChoice.ShowAccount));
    }

    [Fact]
    public void AMissingAccountKeepsAnEntryOfItsOwn()
    {
        var atlas = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude", Account = "claude-gone" }] }).Tabs.Single();
        Assert.Equal(["", "claude-gone"], atlas.AgentChoices.Where(c => c.Llm == "claude").Select(c => c.AccountId));
        Assert.Equal("claude-gone", atlas.SelectedAgentChoice!.AccountId);
        Assert.Equal(Loc.Format("account.missing", "claude-gone"), atlas.SelectedAgentChoice.AccountName);
        Assert.DoesNotContain(atlas.AgentChoices, c => c.Llm == "codex" && c.ShowAccount);
    }

    [Fact]
    public void AKnownLoginStatusJoinsTheAccountTooltip()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [Work], Tabs = [new() { Name = "Atlas", Llm = "claude" }] });
        var atlas = vm.Tabs.Single();
        Assert.DoesNotContain(Loc.Get("account.status.out"), atlas.AgentChoices.Single(c => c.AccountId == "claude-work").Tip);
        vm.AccountsEditor("claude")!.ShowSampleStatus("claude"); // default: logged in, Work: logged out
        var tip = atlas.AgentChoices.Single(c => c.AccountId == "claude-work").Tip!;
        Assert.EndsWith("\n" + Loc.Get("account.status.out"), tip);
        Assert.Contains("namn@example.com", atlas.AgentChoices.First(c => c.Llm == "claude").Tip);
    }

    [Fact]
    public void SettingsAddRenameRemoveAndLogIn()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude" }] });
        var claude = vm.Setup.Agents.Single(a => a.Cli == "claude");
        Assert.True(claude.SupportsAccounts);
        Assert.False(vm.Setup.Agents.Single(a => a.Cli == "agy").SupportsAccounts);
        var accounts = claude.Accounts!;
        var standard = Assert.Single(accounts.Rows);
        Assert.True(standard.IsDefault);
        Assert.False(standard.CanEdit);
        Assert.Equal("~/.claude", standard.Directory);

        Assert.False(accounts.Add());
        accounts.NewName = "Work";
        Assert.True(accounts.Add());
        var work = accounts.Rows[1];
        Assert.Equal("~/.claude-work", work.Directory);
        Assert.Contains(vm.Tabs[0].AgentChoices, c => c.AccountId == "claude-work");
        vm.Tabs[0].Account = "claude-work";
        Assert.Equal(Loc.FormatCount("account.usage", 1), work.UsageText);

        work.Name = "Job";
        Assert.Equal("Job", ConfigStore.Load().Accounts.Single().Name);
        Assert.Equal("claude-work", ConfigStore.Load().Accounts.Single().Id);
        Assert.Equal("Job", vm.Tabs[0].AccountLabel);

        var name = Loc.Format("account.login.tab", "Job");
        work.Login();
        var login = Assert.Single(TestTerminal.For(name)).Tabs.Single();
        Assert.Contains("export CLAUDE_CONFIG_DIR=~/'.claude-work'", login.Script);

        work.Remove();
        Assert.Single(accounts.Rows);
        Assert.Empty(ConfigStore.Load().Accounts);
        Assert.Equal("", vm.Tabs[0].Account);
        Assert.DoesNotContain(vm.Tabs[0].AgentChoices, c => c.ShowAccount);
    }

    [Fact]
    public void CodexMetadataComesFromTheTabsAccount()
    {
        Assert.Contains("python3 - ~/'.codex-work' <<'PY'", AutoCompactModels.ProbeFor("~/.codex-work"));
        Assert.Equal(AutoCompactModels.Probe, AutoCompactModels.ProbeFor(null));
        var vm = new MainViewModel(new AppConfig { AutoCompactMode = AutoCompactPolicy.Auto, Accounts = [CodexWork] });
        vm.ApplyCompactMetadata(new Dictionary<string, int> { ["gpt-x"] = 100_000 },
            new Dictionary<string, IReadOnlyDictionary<string, int>> { ["~/.codex-work"] = new Dictionary<string, int> { ["gpt-x"] = 400_000 } });
        var standard = vm.CompactTokens("codex", "gpt-x");
        var work = vm.CompactTokens("codex", "gpt-x", accountDirectory: "~/.codex-work");
        Assert.NotNull(standard);
        Assert.NotNull(work);
        Assert.True(work > standard);
    }

    [Fact]
    public async Task CodexMetadataIsReadForEveryCodexAccount()
    {
        var vm = new MainViewModel(new AppConfig { Accounts = [CodexWork, Work] });
        var read = new List<string>();
        await vm.LoadCompactMetadataAsync(new AppConfig().WslDistro, _ => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>()),
            (_, home) => { read.Add(home); return Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>()); });
        Assert.Equal(["~/.codex-work"], read);
    }

    [Fact]
    public async Task CodexYoloFollowsEveryAccountsConfig()
    {
        var home = Path.Combine(_root, "home");
        var bashrc = Path.Combine(home, ".bashrc");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        var vm = new MainViewModel(new AppConfig { Accounts = [CodexWork] })
        {
            PermissionConfigPath = bashrc,
            CodexHomePath = Path.Combine(home, ".codex"),
            AccountHomePath = d => Path.Combine(home, d[2..]),
        };
        var codex = new CliStatus("codex", "file", "/sample/bin/codex") { Version = "0.170.0", Help = "--dangerously-bypass-approvals-and-sandbox --ask-for-approval --sandbox" };
        var agent = new AgentInfo(codex);
        agent.SelectedMode = agent.ModeChoices.Single(c => c.Mode == AgentMode.Yolo);
        Assert.True(await vm.ApplyAgentModeAsync(agent, yoloConfirmed: true));
        var work = Path.Combine(home, ".codex-work", CodexConfig.FileName);
        Assert.True(CodexConfig.IsYolo(File.ReadAllText(work)));
        Assert.True(CodexConfig.IsYolo(File.ReadAllText(Path.Combine(home, ".codex", CodexConfig.FileName))));
        Assert.Equal(2, vm.ReadCodexConfigs().Count);

        // One account drifted back to the sandbox: the warning shows it although the default account is fine.
        File.WriteAllText(work, "sandbox_mode = \"workspace-write\"\n");
        var states = vm.ReadCodexConfigs();
        Assert.False(CodexConfig.Pick(states, aliasYolo: true)!.IsYolo);
        Assert.True(CodexConfig.Pick(states, aliasYolo: false)!.IsYolo);
    }
}
