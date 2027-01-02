using Avalonia;
using System.Runtime.Versioning;

namespace BoosterAI;

internal static class Program
{
    internal static SingleInstance? Instance { get; private set; }

    /// <summary>Setup (wizard) or uninstall instead of the main window (#131); None for every ordinary start.</summary>
    internal static SetupMode Setup { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // A terminal's placement watcher runs without Avalonia and outlives the main window when needed.
        if (args is [TerminalPlacement.WatchArgument, var requestFile])
        {
            TerminalPlacement.Watch(requestFile);
            return;
        }
        // --play-sound <finished|error|quota-low|quota-back|question> plays one sound effect and exits (manual check, #240).
        if (args is ["--play-sound", var soundName])
        {
            if (SoundCatalog.Parse(soundName) is not { } effect) { Console.Error.WriteLine("unknown sound: " + soundName); Environment.Exit(2); return; }
            new SystemSoundPlayer().PlayAndWait(effect);
            return;
        }
        // --dry-run prints what "Starta" would run, without opening anything.
        if (args.Contains("--dry-run"))
        {
            var at = Array.IndexOf(args, "--config");
            if (at >= 0 && at + 1 < args.Length) ConfigStore.UseFile(args[at + 1]);
            var cfg = ConfigStore.Load();
            var tabs = TabGroups.Flatten(cfg.Tabs).Where(t => t.Enabled).ToList();
            // Dry-run stays read-only and reports the same known-capacity policy as a new launch.
            var compactModels = cfg.AutoCompactMode == AutoCompactPolicy.Auto && tabs.Any(t => t.Llm == "codex")
                ? AutoCompactModels.ReadCodexAsync(cfg.WslDistro).GetAwaiter().GetResult() : null;
            Accounts.Resolve(cfg, tabs);
            // The global Claude advisor (#303) goes to every Claude tab, whatever the account, as a launch copies it.
            foreach (var tab in tabs) tab.Advisor = tab.Llm == "claude" ? cfg.ClaudeAdvisor : null;
            Console.WriteLine($"claude advisor (Settings > AI agents > Claude, every Claude tab and subtab): {cfg.ClaudeAdvisor}");
            foreach (var tab in tabs.Where(t => t.Llm == "claude"))
                Console.WriteLine($"advisor {tab.Name} (model {tab.Model}): " + (AdvisorPolicy.Evaluate(tab.Llm, tab.Model, tab.Advisor) == AdvisorPolicy.Verdict.Ok
                    ? $"--advisor {tab.Advisor}" : $"not sent ({AdvisorPolicy.Evaluate(tab.Llm, tab.Model, tab.Advisor)}), CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1"));
            foreach (var tab in tabs)
            {
                var models = compactModels is not null && tab.Llm == "codex" && tab.AccountDirectory is { } home
                    ? AutoCompactModels.ReadCodexAsync(cfg.WslDistro, home).GetAwaiter().GetResult() : compactModels;
                tab.CompactTokens = AutoCompactPolicy.Resolve(cfg, tab.Llm, tab.Model, tab.Orkester, models);
            }
            // Each chosen account (#186): the variable the tab exports, or why the launch would refuse the tab.
            foreach (var tab in tabs.Where(t => Accounts.Supports(t.Llm)))
                Console.WriteLine($"account {tab.Name}: " + (Accounts.IsMissing(tab) ? $"missing account id {tab.Account} (Start refuses the tab)"
                    : tab.AccountDirectory is { } accountDir ? $"{Accounts.DisplayName(cfg, tab.Llm, tab.Account)}, {Accounts.EnvVar(tab.Llm)}={accountDir}"
                    : $"default ({Accounts.DefaultDirectory(tab.Llm)}, no variable)"));
            foreach (var account in cfg.Accounts.Where(a => Accounts.Supports(a.Agent)))
                Console.WriteLine($"account login {account.Agent} {account.Name} (Settings, visible tab): bash -lic {Accounts.LoginScript(account, "<session>/login/<id>.done")}");
            foreach (var agent in Catalog.Llms.Where(Accounts.Supports))
                Console.WriteLine($"account login {agent} {Accounts.DefaultName(cfg, agent)} (default account, Settings, visible tab): bash -lic {Accounts.DefaultLoginScript(agent, Accounts.DefaultName(cfg, agent), "<session>/login/<id>.done")}");
            // Each Start gets a session directory with a status log per tab; shown here with a placeholder.
            var root = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(TabSession.DefaultRoot) : TabSession.DefaultRoot;
            var dir = root.Replace('\\', '/') + "/<session>";
            var tracks = tabs.Select((_, i) => (TabTrack?)new TabTrack(dir + "/tab-lib.sh", dir, "tab" + (i + 1), cfg.AutoUpdateClis, cfg.AutoClearIdle, cfg.ShowTabLogo, cfg.TabStatusChannel)).ToList();
            for (var i = 0; i < tabs.Count; i++) Console.WriteLine($"{tabs[i].Name}: bash -lic {Launcher.TabScript(tabs[i], null, tracks[i])}");
            // Interactive claude tabs get --settings with the activity hooks and BoosterAI's status line (#199).
            for (var i = 0; i < tabs.Count; i++)
                if (tabs[i].Llm == "claude" && tracks[i] is { } t)
                    Console.WriteLine($"claude settings {tabs[i].Name} ({Launcher.HooksFile(t)}; {t.Id}.claude-plain.json without statusLine is used when python3 is missing): "
                        + TabSession.HooksJson($"{t.Dir}/{t.Id}.log", ClaudeStatusLine.Command(t.Dir), t.StatusChannel));
            // The status reminder (#288): Claude's PostToolUse hook above runs it while the tab status channel is on.
            if (cfg.TabStatusChannel)
                Console.WriteLine($"claude status reminder ({TabChannelAgent.ReminderPath(dir)}, on PATH with the channel on): after a tool call, when "
                    + $"tabN.events and tabN.remind are older than {TabChannelAgent.StatusReminderMinutes} min, adds once per threshold as additionalContext: {TabChannelAgent.Reminder}"
                    + " (codex: none, its hooks run only after the user trusts them)");
            Console.WriteLine($"claude status line ({dir}/{ClaudeStatusLine.ScriptFile}): saves rate_limits five_hour/seven_day (used_percentage, resets_at), spend_limit when present and captured_at to "
                + $"${{CLAUDE_CONFIG_DIR:-~/.claude}}/{ClaudeStatusLine.SnapshotFile}, then runs the user's own statusLine (project .claude/settings.local.json, .claude/settings.json, "
                + "then the account's settings.json) with the same input and prints its output");
            // Interactive agy tabs get --settings with BoosterAI's status line (#206) and, with the channel on, merged MCP allow-rule (#408).
            for (var i = 0; i < tabs.Count; i++)
                if (tabs[i].Llm == "agy" && tracks[i] is { } t)
                    Console.WriteLine($"agy settings {tabs[i].Name} ({Launcher.AgySettingsFile(t)}; {t.Id}.agy-replace.json when user has a replacing statusLine, {t.Id}.agy-plain.json when python3 is missing; user permissions from settings.json are merged when the channel is on): "
                        + TabSession.AgySettingsJson(AgyStatusLine.Command(t.Dir), stackWithDefault: true, allowChannelMcp: t.StatusChannel));
            // ↻ and Restart all on an ended tab (#319): continue the conversation and send the start command into it, if the tab has one; a continuation that does not get going falls back once to a fresh start with it (#235).
            for (var i = 0; i < tabs.Count; i++)
                if (Launcher.CanContinue(tabs[i]) && tracks[i] is { } rt)
                    Console.WriteLine($"{tabs[i].Name} ↻ on an ended tab, continue + start command (falls back once to a fresh start with it when the continuation exits with an error within {Launcher.ResumeGraceSeconds} s): {Launcher.RestartScript(tabs[i], rt, resume: true, resumeCommand: true)}");
            // A model change keeps the conversation without sending the command again (#319 leaves it so: the command already ran in it).
            for (var i = 0; i < tabs.Count; i++)
                if (Launcher.CanResume(tabs[i], tabs[i]) && tracks[i] is { } mt)
                    Console.WriteLine($"{tabs[i].Name} restart after a model change (conversation kept, no command): {Launcher.RestartScript(tabs[i], mt, resume: true)}");
            // A model switch (#279): the in-place restart with the new choices and the continuation prompt, never --continue.
            for (var i = 0; i < tabs.Count; i++)
                if (tabs[i].Llm is "claude" or "codex" or "agy" && tracks[i] is { } st)
                    Console.WriteLine($"{tabs[i].Name} restart after a model switch (continuation prompt): {Launcher.RestartScript(tabs[i], st, resume: false, ModelSwitch.ContinuationPrompt)}");
            // The context handover (#375): a fresh start of another agent (here the example change claude <-> codex) first writes
            // tabN.handoff.md from the previous session; the new CLI gets the handover prompt when it came, else the prompt it had without.
            Console.WriteLine($"context handover (#375, ContextHandoff {Handoff.Normalize(cfg.ContextHandoff)}; ask: ↻ asks Send along / Start without / Cancel, the switch question has a "
                + $"checkbox, an automatic switch and Restart all send it along): {Handoff.ScriptFile} writes <session>/tabN.handoff.md (at most {Handoff.MaxBytes} bytes, "
                + "recent prompts and shortened replies from the claude/codex transcript, the latest status channel status and open questions, git status and recent commits, "
                + "values of *KEY*/*TOKEN*/*SECRET*/*PASSWORD* variables and known token formats redacted); no transcript (claude/codex) or a failure: no file, the usual prompt");
            for (var i = 0; i < tabs.Count; i++)
                if (tabs[i].Llm is "claude" or "codex" or "agy" && tracks[i] is { } ht && !StartCommands.RunsOnce(tabs[i]))
                {
                    var to = ConfigStore.Copy(new AppConfig { Tabs = [tabs[i]] }).Tabs[0];
                    to.Llm = tabs[i].Llm == "codex" ? "claude" : "codex";
                    to.Model = Catalog.StandardModel;
                    to.Account = "";
                    to.AccountDirectory = null;
                    var plan = Handoff.For(ht, Launcher.InWsl(tabs[i]), Launcher.InWsl(to), null);
                    Console.WriteLine($"{tabs[i].Name} restart after a model switch to {to.Llm} with context handover: {Launcher.RestartScript(to, ht, resume: false, ModelSwitch.ContinuationPrompt, handoff: plan)}");
                    Console.WriteLine($"{tabs[i].Name} manual change to {to.Llm} with context handover: {Launcher.RestartScript(to, ht, resume: false, handoff: plan)}");
                }
            // Every interactive agy launch path passes that file (#212); the example stands in when no enabled tab uses agy.
            var agyTabs = Enumerable.Range(0, tabs.Count).Where(i => tabs[i].Llm == "agy" && tracks[i] is not null)
                .Select(i => (Tab: tabs[i], Track: tracks[i]!)).ToList();
            if (agyTabs.Count == 0)
                agyTabs.Add((new TabConfig { Name = "agy example", Directory = "~", Llm = "agy", Orkester = true },
                    new TabTrack(dir + "/tab-lib.sh", dir, "tab" + (tabs.Count + 1), cfg.AutoUpdateClis, cfg.AutoClearIdle, cfg.ShowTabLogo, cfg.TabStatusChannel)));
            foreach (var (tab, t) in agyTabs)
                foreach (var (path, script) in Launcher.AgyLaunchPaths(tab, t))
                    Console.WriteLine($"agy launch {tab.Name}, {path}: {script}");
            Console.WriteLine($"agy status line ({dir}/{AgyStatusLine.ScriptFile}): saves quota five_hour/seven_day (highest active used_percentage, resets_at) and captured_at to "
                + $"~/.gemini/antigravity-cli/{AgyStatusLine.SnapshotFile}, keeping AGY's built-in status line (stack_with_default) or chaining the user's own statusLine from settings.json");
            // bs_update in tab-lib.sh, before the CLI and before each in-place restart.
            Console.WriteLine(cfg.AutoUpdateClis
                ? "cli update (bs_update, at most every 6 h per CLI, state in ~/.local/share/BoosterAI/cli-update of the tab's Linux):"
                : "cli update: off (AutoUpdateClis false)");
            if (cfg.AutoUpdateClis)
                foreach (var (llm, how) in Launcher.CliUpdateCommands) Console.WriteLine($"  {llm}: {how}");
            Console.WriteLine(cfg.AutoClearIdle
                ? $"auto-clear: after {AutoClear.Minutes(cfg.AutoClearMinutes)} min idle, claude tabs (bs_run ... input) get /clear once per idle period"
                : "auto-clear: off (AutoClearIdle false)");
            // The active tab and typing (#302, #307): every interactive agent runs under bs_pty, requests only where named above.
            Console.WriteLine("active tab and typing (#302, #307): every interactive agent tab runs under bs_pty (python3, a terminal); bs_run ... input also takes input requests "
                + "(claude with auto-clear or the orchestra), bs_run ... focus only logs focus-in/focus-out and input-typed; both mirror the CLI's output to tabN.screen and take keys, a size and redraws from tabN.term "
                + "(mirror-ready protocol=" + TabMirror.Protocol + ", #366); Run once and shell tabs neither, without python3 plain script");
            for (var i = 0; i < tabs.Count; i++)
                if (tracks[i] is { } ft && tabs[i].Llm != Catalog.ShellOnly && tabs[i].Script is null)
                    Console.WriteLine($"  {tabs[i].Name}: " + (Launcher.PtyMode(tabs[i], ft, Launcher.IsOneShot(tabs[i], null, false)) is { Length: > 0 } mode ? "bs_run ..." + mode : "no bs_pty (Run once)"));
            Console.WriteLine(cfg.ShowTabLogo
                ? "tab logo (bs_logo, #242): after bs_reset of each interactive start, continuation and in-place restart, not for Run once (bs_stream, codex exec, aider -m); "
                    + $"full >= {TabLogo.FullColumns}x{TabLogo.FullLines}, wordmark >= {TabLogo.WordColumns}x{TabLogo.WordLines}, one line >= {TabLogo.LineColumns} columns, "
                    + "still and plain with NO_COLOR or without 256 colours, nothing without a terminal"
                : "tab logo: off (ShowTabLogo false)");
            // The tab status channel (#247) and its agent side (#248): variables, command, MCP server and instruction.
            if (cfg.TabStatusChannel)
            {
                var ct = new TabTrack(dir + "/tab-lib.sh", dir, "tab1", StatusChannel: true);
                Console.WriteLine($"tab status channel (#247, protocol v{TabChannel.Version}): agents append to {dir}/tabN.events, BoosterAI answers in {dir}/tabN.answers/<id>; "
                    + $"each tracked tab exports (tab1) {TabChannelAgent.ExportCommand(ct)[..^4]}");
                Console.WriteLine($"tab status channel agent side (#248, python3): {TabChannelAgent.CommandPath(dir)} status|ask on PATH, {TabChannelAgent.CommandName} mcp is the stdio MCP server "
                    + $"(boosterai_status, boosterai_ask waits up to {TabChannelAgent.AskTimeoutSeconds} s by default, at most {TabChannelAgent.MaxAskTimeoutSeconds} s); not for Run once");
                Console.WriteLine($"tab status channel claude ({TabChannelAgent.McpConfigPath(dir)}, added to the user's own MCP servers):{TabChannelAgent.Arguments("claude", ct)}");
                Console.WriteLine("  " + TabChannelAgent.McpConfigJson(dir).ReplaceLineEndings(" ").Trim());
                Console.WriteLine($"tab status channel codex:{TabChannelAgent.Arguments("codex", ct)}");
                Console.WriteLine($"tab status channel agy ({TabChannelAgent.AgyChannelPath(dir)}, via /var/tmp symlink {TabChannelAgent.AgyChannelVariable} and merged {TabChannelAgent.AgyMcpAllowRule} in tabN.agy.json):{TabChannelAgent.Arguments("agy", ct)}");
                Console.WriteLine("  " + TabChannelAgent.AgyMcpConfigJson(dir).ReplaceLineEndings(" ").Trim());
                Console.WriteLine("tab status channel other agents (aider, openhands, interpreter): variables and the command only, no MCP registration or instruction");
            }
            else Console.WriteLine("tab status channel: off (TabStatusChannel false): no variables, no MCP server, no instruction");
            foreach (var start in Launcher.HiddenWslStarts(tabs, cfg.WslDistro, null, tracks, false))
                Console.WriteLine($"windows hidden (CreateNoWindow): {start.FileName} {string.Join(' ', start.ArgumentList.Take(6))} <host {Launcher.HeadlessColumns}x{Launcher.HeadlessRows}> bash -lic {start.ArgumentList.Last()}");
            Console.WriteLine("wt.exe " + string.Join(' ', Launcher.WindowsTerminalArgs(tabs, cfg.WslDistro, null, tracks, "BoosterAI-<session>", cfg.ZoomPercent)
                .Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
            // "Show the tab in the terminal" (#213): the index comes from the window's tab titles on each click (#336); here
            // a window holding just these tabs in row order, as a fresh launch opens it.
            var shownTitles = tabs.Select(t => TerminalOrder.Title(t.Name)).ToList();
            var shownOwn = tabs.Select((t, i) => (tracks[i]!.Id, TerminalOrder.Title(t.Name))).ToList();
            for (var i = 0; i < tabs.Count; i++)
                Console.WriteLine($"show tab {tabs[i].Name}: " + (TerminalFocus.Build("BoosterAI-<session>", TerminalFocus.Locate(shownTitles, tracks[i]!.Id, shownOwn), windows: true) is { } show
                    ? TerminalFocus.Describe(show) : "(unavailable: the title is not unique in the window)"));
            Console.WriteLine("show tab: Windows only; the index is read on each click from the window's tab titles by UI Automation (hidden powershell.exe), "
                + "else from <session>/window-order; an agent's title ending with the tab's name after a delimiter (\"⠙ task | Atlas\") is that tab (#341), "
                + "an unrecognised title is filled in from window-order when the window kept its shape (#338); a tab still not found or sharing its title "
                + "with a foreign tab is not focused and its status popup opens with the reason");
            // Tabs follow the row order (#254): a tab opened later is moved into place, and so are reordered rows.
            if (tabs.Count >= 2)
            {
                var ids = tracks.Select(t => t!.Id).ToList();
                var again = "tab" + (tabs.Count + 1);
                var restarted = TerminalOrder.Arrange([.. ids.Skip(1), again], [again, .. ids.Skip(1)]);
                Console.WriteLine($"terminal order, {tabs[0].Name} reopened as {again} (appended last, belongs first): "
                    + TerminalFocus.Describe(TerminalOrder.Build("BoosterAI-<session>", restarted, 0)!));
                var swapped = TerminalOrder.Arrange(ids.Cast<string?>().ToList(), [ids[1], ids[0], .. ids.Skip(2)]);
                Console.WriteLine($"terminal order, {tabs[0].Name} and {tabs[1].Name} swapped: "
                    + TerminalFocus.Describe(TerminalOrder.Build("BoosterAI-<session>", swapped, null)!));
            }
            Console.WriteLine("terminal order: Windows only; reads the window's tab titles by UI Automation (hidden powershell.exe) when BoosterAI owns the window, "
                + "else uses <session>/window-order; off when Windows Terminal's newTabPosition is afterCurrentTab; decisions in <session>/terminal-order.log; "
                + "Linux terminals keep their own order");
            // macOS preview (#618): one executable .command file per tab, opened in Terminal.
            foreach (var mac in Launcher.MacCommands(tabs, null, tracks, "<tmp>/BoosterAI-tabs"))
                Console.WriteLine($"macos: write {mac.File} (mode 700): {mac.Content.Replace("\n", " ⏎ ")}; then {mac.Open.Exe} {string.Join(' ', mac.Open.Args)}");
            // #635: with the terminal hidden (ShowWsl off) macOS starts each tab in the same windowless PTY host as Linux (below).
            Console.WriteLine("macos hidden terminal (ShowWsl " + (cfg.ShowWsl ? "on: not used, the Terminal windows above open" : "off: used for starts and restarts")
                + "; needs python3 from the Command Line Tools or on PATH, else the Terminal windows above open"
                + (OperatingSystem.IsMacOS() ? Launcher.CanRunHeadless() ? ", found" : ", missing here" : "") + "): the linux hidden calls below");
            if (OperatingSystem.IsLinux())
                Console.WriteLine($"linux terminal: {cfg.LinuxTerminal} -> " + (cfg.LinuxTerminal != "auto" ? cfg.LinuxTerminal
                    : Launcher.LinuxTerminals.Skip(1).FirstOrDefault(Launcher.OnPath) ?? "(none found)"));
            foreach (var term in new[] { "gnome-terminal", "ptyxis" })
                foreach (var call in Launcher.LinuxCommands(tabs, term, null, tracks, cfg.ZoomPercent))
                    Console.WriteLine($"linux {term}: {call.Exe} " + string.Join(' ', call.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
            foreach (var term in Launcher.LinuxTerminals.Skip(1))
                foreach (var call in Launcher.LinuxRestartCommands(tabs, term, null, tracks, cfg.ZoomPercent))
                    Console.WriteLine($"linux restart {term} (safe new-window fallback): {call.Exe} " + string.Join(' ', call.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
            // #566: with the terminal hidden (ShowWsl off) Linux starts each tab in a windowless PTY host instead of a terminal.
            Console.WriteLine("linux hidden terminal (ShowWsl " + (cfg.ShowWsl ? "on: not used, the terminal above opens" : "off: used for starts and restarts")
                + (Launcher.CanRunHeadless() ? "" : "; python3 missing, so the terminal above opens") + "):");
            foreach (var call in Launcher.HeadlessCommands(tabs, null, tracks))
                Console.WriteLine($"linux hidden: {call.Exe} {call.Args[0]} {call.Args[1]} <host {Launcher.HeadlessColumns}x{Launcher.HeadlessRows}> "
                    + string.Join(' ', call.Args.Skip(3).Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
            if (tabs.Count > 0)
                Console.WriteLine("linux ptyxis cold start (no instance yet): restore-session is off until the tabs are open; if it cannot be, the first call uses --tab instead of --tab-with-profile=default --new-window");
            PrintSetup(cfg, tabs);
            Console.WriteLine($"Windows profile (zoom {cfg.ZoomPercent}%): {Launcher.ZoomFragmentPath}:");
            Console.Write(Launcher.ZoomFragmentJson(cfg.ZoomPercent));
            if (cfg.ZoomPercent > 0)
            {
                foreach (var term in new[] { "gnome-terminal", "kitty", "wezterm" })
                    Console.WriteLine($"zoom {cfg.ZoomPercent}%: {term} {string.Join(' ', Launcher.LinuxZoomArgs(term, cfg.ZoomPercent))}");
            }
            return;
        }
        if (args.Contains("--dry-run-close"))
        {
            foreach (var llm in new[] { "claude", "codex", "agy", "aider" })
                Console.WriteLine(llm + ": " + Launcher.SaveAndCloseScript(new TabConfig { Llm = llm }, "example-token"));
            // #378: the save turn with the digest that the next Start all offers (setting Ask or Always), for an example tab.
            var example = new TabConfig { Id = "0123456789abcdef", Llm = "claude", Directory = "~/project" };
            var exampleTrack = new TabTrack("/sessions/example/tab-lib.sh", "/sessions/example", "tab1");
            var exampleFile = "/resume/" + ResumeContext.FileName(example.Id);
            Console.WriteLine("claude with the context for the next start:\n"
                + Launcher.SaveAndCloseScript(example, "example-token", Handoff.Step(exampleTrack, example, exampleFile, 1_800_000_000_000, to: null)));
            Console.WriteLine("Start all first prompt with that context copied to the receiving session:\n"
                + ResumeContext.Prompt(new ResumeCandidate(example.Id, "Project", Handoff.Label(example), new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc),
                    "/sessions/next/tab1.0123456789abcdef0123456789abcdef.resume.md")));
            Console.WriteLine("Close recorded tab (example PID/starttime):\n" + Launcher.CloseTabScript(12345, 67890, exitCleanly: true));
            return;
        }
        // --dry-run-install prints what the setup wizard's Install and --uninstall would do; nothing changes.
        if (args.Contains(Installer.DryRunFlag))
        {
            var at = Array.IndexOf(args, "--config");
            if (at >= 0 && at + 1 < args.Length) ConfigStore.UseFile(args[at + 1]);
            Loc.Init(ConfigStore.TryRead()?.Language);
            Console.WriteLine("setup mode of this start: " + Installer.Detect(args.Where(a => a != Installer.DryRunFlag).ToArray(), Environment.ProcessPath));
            Console.Write(Installer.DryRun(Installer.CurrentPlan()));
            return;
        }
        var shot = Screenshot.Parse(args);
        if (shot is not null)
        {
            Environment.ExitCode = Screenshot.Run(shot);
            return;
        }
        // A BoosterAI-Setup*.exe, --install or --uninstall: the wizard or the uninstall confirmation. They do not
        // enter the single-instance guard, so they run beside a running BoosterAI (which the install then replaces).
        Setup = Installer.Detect(args, Environment.ProcessPath);
        if (Setup != SetupMode.None)
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine(Loc.Get("setup.error.windowsOnly"));
                Environment.ExitCode = 1;
                return;
            }
            if (Installer.IsQuiet(args, Environment.ProcessPath))
            {
                Environment.ExitCode = RunQuietSetup();
                return;
            }
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }
        SingleInstance? instance;
        try { instance = SingleInstance.Enter(activate: !args.Contains("--background"), question: Notifier.IsQuestionLaunch(args)); }
        catch (IOException e)
        {
            Console.Error.WriteLine(e.Message);
            Environment.ExitCode = 1;
            return;
        }
        if (instance is null) return;
        using (instance)
        {
            Instance = instance;
            try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
            finally { Instance = null; }
        }
    }

    [SupportedOSPlatform("windows")]
    private static int RunQuietSetup()
    {
        // No Avalonia and no window; texts (shortcut description, errors) follow the config's language.
        Loc.Init(ConfigStore.Load().Language);
        var plan = Installer.CurrentPlan();
        return Installer.RunQuiet(Setup,
            () => Installer.Install(plan, null, [], null, new Progress<string>()),
            () => Installer.Uninstall(plan),
            ConfigStore.FileNextToConfig(Installer.LogName));
    }

    /// <summary>The setup check and the install and alias commands it can offer (#74); nothing is run.</summary>
    private static void PrintSetup(AppConfig cfg, List<TabConfig> tabs)
    {
        Console.WriteLine("setup check (background, no window): Windows: wsl.exe -l -q (WSL_UTF8=1), then wsl.exe -d " + cfg.WslDistro
            + " --exec bash -lic <check>; Linux: bash -lic <check>; <check> = " + Prerequisites.DetectScript);
        Console.WriteLine("setup install WSL (Windows, after confirmation, elevated and visible): " + Prerequisites.WslInstall.Exe + " "
            + string.Join(' ', Prerequisites.WslInstall.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        foreach (var cli in Prerequisites.Clis)
        {
            var tab = new TabConfig { Name = "Install " + cli, Directory = "~", Llm = Catalog.ShellOnly, Script = Prerequisites.InstallScript(cli) };
            Console.WriteLine($"setup install {cli} (visible tab): bash -lic {tab.Script}");
            Console.WriteLine($"setup install {cli} (Windows): wt.exe " + string.Join(' ', Launcher.WindowsTerminalArgs([tab], cfg.WslDistro, null, null, "new", cfg.ZoomPercent)
                .Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        }
        Console.WriteLine("setup full-auto aliases (after confirmation, only for installed CLIs without an alias or function; block appended to ~/.bashrc):");
        Console.Write(Prerequisites.AddAliases(null, Prerequisites.Clis).Replace("\n", "\n  ").Insert(0, "  ").TrimEnd(' '));
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
