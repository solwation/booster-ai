using System.Globalization;
using System.Diagnostics;

namespace BoosterAI;

/// <summary>Opens the enabled tabs in a terminal and starts each tab's AI CLI.</summary>
public static class Launcher
{
    /// <summary>
    /// The bash command a tab runs: cd into its directory, start the CLI through an
    /// interactive login shell (so ~/.bashrc aliases and PATH apply), then leave a shell.
    /// It contains no ';' because Windows Terminal splits its command line on it, and no raw '"' because Windows
    /// Terminal drops those from a new-tab command and wsl.exe then splits it on whitespace (#124; Quote encodes them).
    /// With a <paramref name="track"/>, the shell first sources tab-lib.sh with the tab's name (its title, #66), which logs start, CLI
    /// start and exit code, tracks terminal output timing (bs_run), formats the run-once event stream
    /// (bs_stream), and logs the shell's own exit (see TabSession); the closing shell is then a
    /// child instead of exec so that the exit trap still fires when the tab is closed. Every logging
    /// step is "|| true", so a missing lib never stops the CLI.
    /// </summary>
    public static string TabScript(TabConfig tab, string? prompt = null, TabTrack? track = null, bool resume = false)
    {
        if (tab.Script is { } script) return script;
        // TabConfig.Prompt holds saved context (Close all / WSL maintenance, #378); an explicit prompt argument (e.g. InstallOrkesterPrompt) replaces the start command.
        var includeOrkester = prompt is null && tab.Prompt is not null;
        var effectivePrompt = prompt ?? tab.Prompt;
        var cd = Cd(tab);
        // A chosen account (#186) is exported before everything else, so the update, the CLI and the shell left after it use it.
        var account = Accounts.ExportCommand(tab);
        if (track is null)
        {
            if (tab.Llm == Catalog.ShellOnly) return $"{cd} || true && exec bash";
            return $"{account}{cd} && {LaunchCommand(tab, effectivePrompt, null, resume && CanContinue(tab), true, includeOrkester)} || true && exec bash";
        }
        var cli = LaunchCommand(tab, effectivePrompt, track, resume && CanContinue(tab), true, includeOrkester);
        // The status channel's variables and boosterai-tab on PATH (#248), "" when the setting is off.
        var channel = TabChannelAgent.ExportCommand(track);
        var tracked = tab.Llm == Catalog.ShellOnly
            ? $"{channel}{cd} || true && {Hook("bs_reset")} && {LogoHook(tab, effectivePrompt, false, track)}{Hook("bs_cli")} && bs_run {Quote("bash")}"
            : $"{account}{channel}{cd} && {Hook("bs_reset")} && {LogoHook(tab, effectivePrompt, resume && CanContinue(tab), track)}{UpdateHook(tab, track)}{Hook("bs_cli")} && {cli} && {Hook("bs_done 0")} || {Hook("bs_done $?")} && {Next} && (type bs_shell >/dev/null 2>&1) && bs_shell || bash";
        // Select before executing: an unsuccessful CLI or a shell's exit code must never run the fallback a second
        // time. if/then/else runs the chosen body in the tab's own shell (the tracked PID) and, unlike the earlier
        // eval "$bs_command", needs no double quotes, which Windows Terminal drops from the command (#124, see Quote).
        var plain = TabScript(tab, prompt, resume: resume);
        return $"if . {Quote(track.Lib)} {Quote(track.Dir)} {Quote(track.Id)} {Quote(tab.Name)} 2>/dev/null\nthen {tracked}\nelse {plain}\nfi";
    }

    // In the tab's own shell, not a subshell: stopping a restarted CLI's process group must not take bs_next's loop with it.
    private const string Next = "(type bs_next >/dev/null 2>&1) && bs_next || true";

    /// <summary>
    /// The CLI under tab-lib.sh's bs_run. Every interactive agent runs under bs_pty, which logs focus changes and typing for the
    /// active tab and "You're typing…" (#302, #307). Only an interactive claude with auto-clear or orchestra on also accepts input
    /// requests ("input"), which lets BoosterAI type /clear or reload the orchestra without restarting it; any other interactive
    /// agent gets "focus", where bs_pty never reads or types a request: without hooks nothing tells BoosterAI that it is idle or
    /// that a permission prompt waits, so nothing may be typed into it. One-shot runs (bs_stream, codex exec, aider -m, ...) get neither.
    /// </summary>
    private static string TrackedCommand(string command, TabConfig tab, TabTrack track, bool once) =>
        command.StartsWith("bs_stream ", StringComparison.Ordinal) ? command : "bs_run " + Quote(command) + PtyMode(tab, track, once);

    /// <summary>bs_run's second argument (#307): " input" (requests and focus), " focus" (focus and typing only) or "" (Run once).</summary>
    internal static string PtyMode(TabConfig tab, TabTrack track, bool once) =>
        once ? ""
            : track.AutoClear && AutoClear.Supports(tab.Llm) || tab.Orkester && !tab.NonInteractive && OrchestraReload.Supports(tab.Llm) ? " input"
            : " focus";

    /// <summary>
    /// What tab-lib.sh's bs_next runs in a tab whose CLI BoosterAI stopped for an in-place restart: the CLI
    /// with the new choices, logged like the first one, after a terminal reset (bs_reset, #67). <paramref name="resume"/> keeps the conversation
    /// (claude --continue, codex resume --last) for a model change. It runs in the tab's shell, so it first takes back an account
    /// variable an earlier run exported there and then exports the new choice (#186).
    /// </summary>
    /// <paramref name="prompt"/>: the new CLI's first prompt, as at a start (#279: the continuation prompt after a switch); never with resume.
    /// <paramref name="resumeCommand"/>: a resumed conversation gets the tab's start command as its first prompt (#319, ↻ on an ended tab); a model switch keeps it false.
    /// <paramref name="handoff"/>: the context handover (#375) of a fresh start: its step writes the digest while the old account's
    /// variable is still exported, and the CLI gets the handover prompt when the file came, else <paramref name="prompt"/> as without it.
    public static string RestartScript(TabConfig tab, TabTrack track, bool resume, string? prompt = null, bool resumeCommand = false,
        Handoff.Plan? handoff = null)
    {
        // A shell runs like a tab started as one (TabScript): under bs_run, logged as a CLI. Its cli-start completes the restart
        // (#423) and its end logs cli-exit, so the tab is not left in bs_shell's idle child as an ended CLI that never restarted.
        // Its exit code is the last command typed into it, not a failure. Exiting ends the tab unless it has another restart queued.
        if (tab.Llm == Catalog.ShellOnly)
            return $"{TabChannelAgent.ExportCommand(track)}{Cd(InWsl(tab))} || true && {Hook("bs_reset")} && {RestartLogoHook(tab, resume: false, track)}"
                + $"{Accounts.ResetCommand} && {Hook("bs_cli")} && {{ bs_run {Quote("bash")} || true\n}} && {Hook("bs_done 0")}"
                + $" && {{ [ -f {Quote(track.Dir + "/" + track.Id + ".next")} ] || exit 0\n}}";
        if (resume) handoff = null;
        var launch = handoff is null ? LaunchCommand(tab, resume ? null : prompt, track, resume, resumeCommand, includeOrkester: !resume && prompt is not null)
            : $"if [ -s {Quote(handoff.File)} ]\nthen {LaunchCommand(tab, handoff.Prompt, track, false, includeOrkester: true)}\nelse {LaunchCommand(tab, prompt, track, false, includeOrkester: prompt is not null)}\nfi";
        var step = handoff is null ? "" : handoff.Step + " && ";
        return $"{TabChannelAgent.ExportCommand(track)}{Cd(InWsl(tab))} && {Hook("bs_reset")} && {RestartLogoHook(tab, resume, track)}{step}{UpdateHook(tab, track)}{Accounts.ResetCommand} && {Accounts.ExportCommand(InWsl(tab))}{Hook("bs_cli")} && {launch} && {Hook("bs_done 0")} || {Hook("bs_done $?")}";
    }

    /// <summary>
    /// The step that shows BoosterAI's logo after the terminal reset of a start, restart or continuation (tab-lib.sh's bs_logo, #242),
    /// or "" when the setting is off or the run is one-shot (Run once: claude/agy -p under bs_stream, codex exec, aider -m), whose
    /// output is a log. Once per start: the resume fallback's fresh start (LaunchCommand) does not repeat it.
    /// </summary>
    private static string LogoHook(TabConfig tab, string? prompt, bool resume, TabTrack track) =>
        track.Logo && !IsOneShot(tab, prompt, resume) ? Hook("bs_logo") + " && " : "";

    /// <summary>
    /// The logo step of an in-place restart. The restart runs in the tab's own shell, which sourced tab-lib.sh when the tab
    /// started, possibly from an older BoosterAI without bs_logo; such a shell first loads the session's current logo
    /// script (#243). No ';' (see TabScript): the group ends with a newline.
    /// </summary>
    private static string RestartLogoHook(TabConfig tab, bool resume, TabTrack track) =>
        LogoHook(tab, null, resume, track) is { Length: > 0 } hook
            ? "{ type bs_logo >/dev/null 2>&1 || . " + Quote(track.Dir + "/" + TabLogo.ScriptFile) + " 2>/dev/null || true\n} && " + hook
            : "";

    /// <summary>Run once: the start command (#255: any, not only the orchestra's) without a prompt, not continued, runs once and exits (see CliCommand).</summary>
    internal static bool IsOneShot(TabConfig tab, string? prompt, bool resume) =>
        tab.NonInteractive && StartCommands.Has(tab) && prompt is null && !resume;

    /// <summary>
    /// The step that updates the tab's AI CLI before it starts (tab-lib.sh's bs_update, #60), or "" when the setting is off
    /// or the tab is a shell. It never fails the chain: the CLI starts as installed when the update cannot run.
    /// </summary>
    private static string UpdateHook(TabConfig tab, TabTrack track) =>
        track.UpdateClis && tab.Llm is "claude" or "codex" or "agy" or "aider" ? Hook("bs_update " + tab.Llm) + " && " : "";

    /// <summary>How tab-lib.sh's bs_update updates each CLI, for --dry-run and the docs.</summary>
    public static readonly IReadOnlyList<(string Llm, string How)> CliUpdateCommands =
    [
        ("claude", "claude update (its own check; also updates npm/package-manager installs)"),
        ("codex", "npm install -g @openai/codex@<latest> when npm view @openai/codex version is newer than codex --version and codex lives under npm root -g, otherwise codex update"),
        ("agy", "agy update (its own check)"),
        ("aider", "aider --upgrade (its own check)"),
    ];

    /// <summary>A model change on claude, codex or aider restarts with the same conversation; anything else starts fresh.</summary>
    /// <remarks>Conversations live in the account's directory, so another account always starts fresh (#186).</remarks>
    public static bool CanResume(TabConfig from, TabConfig to) =>
        from.Llm == to.Llm && to.Llm is "claude" or "codex" or "aider" && !(to.NonInteractive && StartCommands.Has(to))
        && from.AccountDirectory == to.AccountDirectory;

    /// <summary>Explicit continuation is interactive; Run once always starts a new run of its command.</summary>
    public static bool CanContinue(TabConfig tab) =>
        tab.Llm is "claude" or "codex" or "agy" or "aider" && !(tab.NonInteractive && StartCommands.Has(tab));

    /// <summary>The settings file whose hooks log busy/idle for an interactive claude tab (written by TabSession.NewTrack).</summary>
    public static string HooksFile(TabTrack track) => $"{track.Dir}/{track.Id}.claude.json";

    /// <summary>The settings file whose status line records quota limits for an interactive agy tab (#206).</summary>
    public static string AgySettingsFile(TabTrack track) => $"{track.Dir}/{track.Id}.agy.json";

    /// <summary>
    /// Every way BoosterAI starts an interactive agy in a tracked tab, for --dry-run and tests (#212): each one passes
    /// --settings with <see cref="AgySettingsFile"/> and --add-dir with the tab's folder (#569). Run once (agy -p) is not listed:
    /// print mode never runs a statusLine, and its one turn already works in the folder it starts in.
    /// </summary>
    public static IEnumerable<(string Path, string Script)> AgyLaunchPaths(TabConfig tab, TabTrack track)
    {
        var interactive = ConfigStore.Copy(new AppConfig { Tabs = [tab] }).Tabs[0];
        interactive.NonInteractive = false;
        yield return ("start", TabScript(interactive, null, track));
        yield return ("initial prompt (orchestra install, -i)", TabScript(interactive, InstallOrkesterPrompt, track));
        yield return ("continue (--continue)", TabScript(interactive, null, track, resume: true));
        yield return ("restart in place (bs_next)", RestartScript(interactive, track, resume: false));
        yield return ("restart in place with conversation (bs_next, --continue)", RestartScript(interactive, track, resume: true, resumeCommand: true));
    }

    private static string Cd(TabConfig tab) => "cd " + DirectoryWord(tab);

    /// <summary>The tab's folder as one shell word (~ expands, the rest is a quoted literal, no raw '"'): what <see cref="Cd"/> enters.</summary>
    private static string DirectoryWord(TabConfig tab) => tab.Directory.Trim() switch
    {
        "" or "~" => "~",
        var d when d.StartsWith("~/") => "~/" + Quote(d[2..]),
        var d => Quote(d),
    };

    private const string CodexOrkester = "$(test -d .agents/skills/orkester && echo '$orkester' || echo /orkester)";

    /// <summary>
    /// Keep a Run once orchestra session alive on CLIs that may drop background work when the turn ends.
    /// The foreground waiter handles multiple polls per command (#698). Leave room for its final fetch and
    /// distinguish a tool yielding control with the command still running from a command timeout.
    /// claude -p waits for background tasks and is re-invoked when they finish, so it gets no note.
    /// No ';' (see TabScript), no quote or '$' (it is quoted for bash and read by the model).
    /// </summary>
    public const string ForegroundWatchNote =
        "(BoosterAI Run once host note: this CLI exits as soon as your turn ends and does not keep background tasks or wake you when they finish. "
        + "Keep queue polling and idle watch in the foreground of this turn, never in a background job. "
        + "When available, run python3 .orchestra/shared/scripts/wait-queue.py with the project watch arguments and --max-wait just below the shortest command timeout. "
        + "For example, set a 1200 second tool timeout and use --max-wait 1080 if limits allow. "
        + "If the tool yields, keep waiting on the same process for the longest supported intervals. On exit 5 repeat the command unchanged. "
        + "If the waiter or option is missing, use blocking waits of at most 60 seconds each, for example sleep 60. "
        + "Keep any uninterruptible wait within 60 seconds. End your turn only when the session is finished.)";

    /// <summary>Seconds within which a resumed CLI's failing exit counts as "the continuation did not get going" (#235).</summary>
    internal const int ResumeGraceSeconds = 15;

    /// <summary>
    /// A resumed start (claude/agy --continue, codex resume --last, aider --restore-chat-history) that fails at once falls back,
    /// once, to the normal fresh start of the same agent, model and settings (with /orkester when the tab has it on, #235).
    /// Detection: the resumed command exits with a code of 1..127 within <see cref="ResumeGraceSeconds"/> seconds. Claude prints
    /// "No conversation found to continue" and exits with code 1, so does any CLI that dies at startup. A normal session lasts
    /// longer, a user quit usually ends with code 0, and an exit by signal (128 and up, such as BoosterAI's own restart that stops
    /// the CLI with TERM) never counts, so a session that ran is not relaunched. The fresh start is not guarded again, so it
    /// cannot loop. Plain shell (no ';', see TabScript), runs in the tab's own shell, so it needs nothing from tab-lib.sh.
    /// </summary>
    private static string LaunchCommand(TabConfig tab, string? prompt, TabTrack? track, bool resume, bool resumeCommand = false, bool includeOrkester = false)
    {
        if (tab.ResumeSession is not null) return LaunchOnce(tab, prompt, track, resume, resumeCommand, includeOrkester);
        if (!resume || tab.Llm is not ("claude" or "codex" or "agy" or "aider")) return LaunchOnce(tab, prompt, track, resume, includeOrkester: includeOrkester);
        var again = track is null ? "" : Hook("bs_reset") + " && " + Hook("bs_cli") + " && ";
        // Timed on /proc/uptime, not bash's SECONDS: that follows the wall clock, which WSL steps by about 13 s every few
        // seconds on some machines (#278, #280), so a quick failure could look slow or a session that ran look quick.
        // macOS has no /proc/uptime (#635): there SECONDS times it, as its clock is not stepped like WSL's.
        return "{ bs_t=$(cut -d. -f1 /proc/uptime 2>/dev/null || echo $SECONDS)\n" + LaunchOnce(tab, prompt, track, true, resumeCommand, includeOrkester) + " || {\nbs_rc=$?\n"
            + "if [ $bs_rc -lt 128 ] && [ $(($(cut -d. -f1 /proc/uptime 2>/dev/null || echo $SECONDS) - bs_t)) -lt " + ResumeGraceSeconds + " ]\nthen "
            + again + LaunchOnce(tab, prompt, track, false, includeOrkester: includeOrkester) + "\nelse (exit $bs_rc)\nfi\n}\n}";
    }

    private static string LaunchOnce(TabConfig tab, string? prompt, TabTrack? track, bool resume, bool resumeCommand = false, bool includeOrkester = false)
    {
        string Build(bool compact)
        {
            var cli = CliCommand(tab, prompt, track, resume, compact, resumeCommand, includeOrkester);
            return ClaudeEnvironment(tab) + (track is null ? cli : TrackedCommand(cli, tab, track, IsOneShot(tab, prompt, resume)));
        }
        var selected = Build(true);
        return tab.Llm == "claude" && tab.CompactTokens is { } n && AutoCompact.ValidValue("claude", n)
            ? AutoCompact.GuardClaude(selected, Build(false)) : selected;
    }

    /// <summary>
    /// The away-summary ("recap") opt-out every claude tab gets, whatever the model (#241): each recap is an extra model call
    /// on returning to an idle session, and BoosterAI's tabs sit idle a lot. The variable wins over the user's
    /// awaySummaryEnabled setting, which stays untouched.
    /// </summary>
    public const string RecapOptOut = "CLAUDE_CODE_ENABLE_AWAY_SUMMARY=0";

    /// <summary>Codex's counterpart (#241): its TUI writes "automatic recaps" too; a per-run override, so ~/.codex/config.toml stays as it is.</summary>
    public const string CodexRecapOptOut = "-c tui.auto_recap=false";

    // Scope the documented opt-outs to the CLI/runner, including shell aliases and streamed one-shot runs.
    // Invalid cost-policy choices must not fall back to a saved advisor either. Never change user settings.
    private static string ClaudeEnvironment(TabConfig tab) => tab.Llm != "claude" ? ""
        : RecapOptOut + " " + (AdvisorPolicy.Evaluate(tab.Llm, tab.Model, tab.Advisor) != AdvisorPolicy.Verdict.Ok
            ? "CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 " : "")
            + (Catalog.DisplayEffort(tab.Llm, tab.Effort).Length == 0 ? ClaudeStandardEffort + " " : "");

    /// <summary>The name claude's --model and /model take for its own default model, ignoring the account's saved one (#615).</summary>
    public const string ClaudeDefaultModel = "default";

    /// <summary>
    /// A Standard-effort claude tab's effort (#615). claude 2.1.351 keeps /effort's pick per model in the account's settings.json
    /// (modelSettings.&lt;id&gt;.effortLevel) and applies it to any launch without --effort; neither --effort auto nor --settings
    /// override it, only this variable does. It also makes /effort refuse for that session, so a live effort change from
    /// Standard restarts (<see cref="LiveModelSwitch"/>).
    /// </summary>
    public const string ClaudeStandardEffort = "CLAUDE_CODE_EFFORT_LEVEL=auto";

    /// <summary>
    /// Combines a context handover or saved-context prompt with the tab's orchestra start command when the tab is an
    /// interactive orchestra tab (#609): <c>/orkester [args] &lt;prompt&gt;</c> for claude, <see cref="StartCommands.OrkesterInstruction"/>
    /// followed by the prompt for agents without the command, and the prompt unchanged when the orchestra is off.
    /// Codex uses <see cref="CodexOrkester"/> directly in <see cref="CliCommand"/> so the skill check runs in bash.
    /// </summary>
    internal static string? CombineOrkesterPrompt(TabConfig tab, string? prompt, bool includeOrkester) =>
        prompt is null ? null
        : includeOrkester && tab.Orkester && !tab.NonInteractive && StartCommands.Text(tab) is { } start
            ? start + " " + prompt
            : prompt;

    private static string CliCommand(TabConfig tab, string? prompt, TabTrack? track, bool resume, bool compact = true, bool resumeCommand = false, bool includeOrkester = false)
    {
        // OpenHands has no --model and its --last conversation is global, not scoped to cwd.
        if (tab.Llm == "openhands") return OpenHandsCommand(tab, prompt, includeOrkester);
        if (tab.Llm == "interpreter") return InterpreterCli.Command(tab, prompt, track, includeOrkester);
        var args = new List<string>();
        if (compact && AutoCompact.Arguments(tab.Llm, tab.CompactTokens) is { Length: > 0 } compactArgs) args.Add(compactArgs);
        if (tab.Llm == "codex") args.Add(CodexRecapOptOut);
        if (resume && tab.Llm is "claude" or "agy") args.Add(tab.ResumeSession is { } id && tab.Llm == "claude" ? "--resume " + Quote(id) : "--continue");
        if (resume && tab.Llm == "aider") args.Add("--restore-chat-history");
        if (tab.Model != Catalog.StandardModel) args.Add("--model " + Quote(tab.Model));
        // Standard belongs to the tab, not the account (#615): claude's /model saves its pick as the account's default, so a
        // Standard tab names claude's own default rather than inheriting another tab's saved model.
        else if (tab.Llm == "claude") args.Add("--model " + ClaudeDefaultModel);
        if (EffortArgument(tab.Llm, tab.Effort) is { Length: > 0 } effortArg) args.Add(effortArg);
        if (AdvisorPolicy.Evaluate(tab.Llm, tab.Model, tab.Advisor) == AdvisorPolicy.Verdict.Ok)
            args.Add("--advisor " + Quote(tab.Advisor!));
        // One-shot mode applies to the start command only; a given prompt (the install) stays interactive.
        var once = IsOneShot(tab, prompt, resume);
        // A resumed conversation gets no first prompt unless the caller asks for the start command (#319: ↻ continues the
        // conversation and sends the command into it, claude --continue '/orkester', codex resume --last, agy --continue -i); a given prompt is for a fresh start only.
        if (resume && !resumeCommand) { }
        else if (prompt is not null && !resume)
        {
            if (includeOrkester && tab.Orkester && !tab.NonInteractive && tab.Llm == "codex")
            {
                var after = StartCommands.Arguments(tab) is { Length: > 0 } extra ? " " + extra + " " + prompt : " " + prompt;
                args.Add(CodexOrkester + Quote(after));
            }
            else
            {
                var combined = CombineOrkesterPrompt(tab, prompt, includeOrkester)!;
                if (tab.Llm == "agy") args.Add("-i " + Quote(combined));
                else if (tab.Llm == "aider") args.Add("-m " + Quote(combined));
                else args.Add(Quote(combined));
            }
        }
        else if (StartCommands.Text(tab) is { } start)
        {
            // The start command (#255) with its arguments. Only the orchestra's Run once gets the foreground note (#49): it is the
            // one that keeps watching; any other command ends with its turn.
            var note = tab.Orkester && once ? " " + ForegroundWatchNote : "";
            var after = StartCommands.Arguments(tab) is { Length: > 0 } extra ? " " + extra + note : note;
            args.Add(tab.Llm switch
            {
                "agy" => once ? "-p " + Quote(start + note) : "-i " + Quote(start),
                // Codex invokes repository skills as $name; repositories without one get the slash text.
                // The substitution yields one word without whitespace, so it is safe unquoted (no raw '"', see Quote).
                "codex" when tab.Orkester => CodexOrkester + (after.Length > 0 ? Quote(after) : ""),
                "codex" => Quote(start),
                "aider" => "-m " + Quote(start + note),
                _ when once => "-p " + Quote(start),
                _ => Quote(start),
            });
        }
        // An interactive claude reports busy/idle through hooks; a one-shot run is busy until it exits.
        if (track is not null && tab.Llm == "claude" && !once) args.Add("--settings " + Quote(HooksFile(track)));
        // An interactive agy records quota usage through its statusLine (#206).
        if (track is not null && tab.Llm == "agy" && !once) args.Add("--settings " + Quote(AgySettingsFile(track)));
        // agy -i runs its first turn before the folder it starts in joins its workspaces, and the first --add-dir becomes its
        // working directory, so an interactive agy names the tab's folder first, before the status channel's folder (#569).
        if (tab.Llm == "agy" && !once) args.Add("--add-dir " + DirectoryWord(InWsl(tab)));
        // The status channel's MCP server and instruction (#248), last so that no variadic option takes the prompt; never Run once.
        if (!once && TabChannelAgent.Arguments(tab.Llm, track) is { Length: > 0 } channel) args.Add(channel[1..]);
        var cli = string.Join(' ', new[] { tab.Llm }.Concat(args));
        if (once && tab.Llm == "codex") cli = "codex exec" + cli["codex".Length..];
        if (resume && tab.Llm == "codex") cli = "codex resume " + (tab.ResumeSession is { } id ? Quote(id) : "--last") + cli["codex".Length..];
        // claude -p and agy -p only print the final answer; their event streams, read by tab-lib.sh's
        // bs_stream, show the text and tool calls as they happen. codex exec already prints progress.
        // Without a lib (no track) they stay in text mode.
        if (once && track is not null && tab.Llm != "codex" && tab.Llm != "aider")
            cli = "bs_stream " + cli + (tab.Llm == "claude" ? " --output-format stream-json --verbose" : " --output-format stream-json");
        return cli;
    }

    /// <summary>The CLI flag for a non-standard effort level (#594), or "" for standard or unsupported agents.</summary>
    internal static string EffortArgument(string llm, string? effort)
    {
        var level = Catalog.DisplayEffort(llm, effort);
        if (level.Length == 0) return "";
        return llm switch
        {
            "claude" or "agy" => "--effort " + Quote(level),
            "codex" => "-c " + Quote($"model_reasoning_effort=\"{level}\""),
            _ => "",
        };
    }

    private static string OpenHandsCommand(TabConfig tab, string? prompt, bool includeOrkester = false)
    {
        var command = tab.Model == Catalog.StandardModel ? "openhands"
            : "LLM_MODEL=" + Quote(tab.Model) + " openhands --override-with-envs";
        // Restart starts fresh: choosing --resume --last could resume another project's work.
        var task = CombineOrkesterPrompt(tab, prompt, includeOrkester) ?? StartCommands.Text(tab);
        if (IsOneShot(tab, prompt, false))
            command += " --headless --task " + Quote(task + (tab.Orkester ? " " + ForegroundWatchNote : ""));
        else if (task is not null)
            command += " --task " + Quote(task);
        return command;
    }

    /// <summary>Whether Close all can safely target the tab's own conversation for a save turn.</summary>
    public static bool CanSaveAndClose(TabConfig tab) => tab.Llm is "claude" or "codex" or "agy" or "aider";

    /// <summary>
    /// Stops what runs in the foreground of the tab whose shell is <paramref name="shellPid"/> (the CLI's process
    /// group, found through the tty's foreground group), never the shell itself; its chain then runs bs_next.
    /// </summary>
    public static string StopForegroundScript(int shellPid) =>
        ProcShell + $"g=$(bs_pstat {shellPid} | cut -d' ' -f8) && [ \"$g\" -gt 0 ] && [ \"$g\" != {shellPid} ] && kill -TERM -- -$g";

    /// <summary>
    /// Shell functions that read a process alike on Linux and macOS (#635), for the tab-control scripts and tab-lib.sh.
    /// <c>bs_pstat &lt;pid&gt;</c> prints /proc/&lt;pid&gt;/stat where /proc exists (Linux, WSL). Elsewhere (macOS) it prints a line of
    /// the same shape from ps: "&lt;pid&gt; (p) &lt;state&gt; &lt;ppid&gt; &lt;pgrp&gt; 0 0 &lt;tpgid&gt;", thirteen zeros and the start time in field 22,
    /// there in epoch seconds (ps lstart), which the tab log records and <see cref="TabSession.Liveness"/> reads with libproc.
    /// <c>bs_kids &lt;pid&gt;</c> prints the children's PIDs (/proc's children list, else pgrep -P). BS_PROC_PS=1 takes the ps path on
    /// Linux too, so tests check it where /proc exists (GNU date -d stands in for BSD date -j there).
    /// </summary>
    internal const string ProcShell = """
bs_pstat() {
  if [ -z "$BS_PROC_PS" ] && [ -e /proc/self/stat ]; then cat "/proc/$1/stat" 2>/dev/null; return; fi
  local l t
  l=$(LC_ALL=C ps -o state= -o ppid= -o pgid= -o tpgid= -o lstart= -p "$1" 2>/dev/null) || return 1
  set -- "$1" $l
  [ $# -ge 10 ] || return 1
  t=$(LC_ALL=C date -j -f '%b %d %T %Y' "$7 $8 $9 ${10}" +%s 2>/dev/null || LC_ALL=C date -d "$7 $8 $9 ${10}" +%s 2>/dev/null) || return 1
  printf '%s (p) %s %s %s 0 0 %s 0 0 0 0 0 0 0 0 0 0 0 0 0 %s\n' "$1" "${2:0:1}" "$3" "$4" "$5" "$t"
}
bs_kids() {
  if [ -z "$BS_PROC_PS" ] && [ -e /proc/self/stat ]; then cat "/proc/$1/task/$1/children" 2>/dev/null; return; fi
  pgrep -P "$1" 2>/dev/null || true
}

""";

    public static void StopForeground(int shellPid, string wslDistro)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("wsl.exe") { ArgumentList = { "-d", wslDistro, "-e", "bash", "-c", StopForegroundScript(shellPid) } }
            : new ProcessStartInfo("bash") { ArgumentList = { "-c", StopForegroundScript(shellPid) } };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using var p = Process.Start(psi);
        p?.WaitForExit(10000);
    }

    public const string SaveAndClosePrompt = "Stop now. Save your work, commit and push what is complete as quickly as possible, then end this turn. Start no new work. Respect repository policy and report anything you could not save or push.";

    /// <summary>A distinct turn after stopping the old CLI; the token prevents an old exit/idle from completing it.</summary>
    /// <param name="handoffStep">The digest step Close all keeps for the next start (#378, <see cref="ResumeContext"/>): it runs after the
    /// save turn and before its cli-exit is logged, so Close all, which closes the tab once it sees that exit, waits for it.</param>
    public static string SaveAndCloseScript(TabConfig tab, string token, string? handoffStep = null)
    {
        var model = tab.Model == Catalog.StandardModel ? "" : " --model " + Quote(tab.Model);
        var command = tab.Llm switch
        {
            "claude" => "bs_stream claude --continue" + model + " -p " + Quote(SaveAndClosePrompt) + " --output-format stream-json --verbose",
            "agy" => "bs_stream agy --continue" + model + " -p " + Quote(SaveAndClosePrompt) + " --output-format stream-json",
            "codex" => "bs_run " + Quote("codex exec resume --last" + model + " " + Quote(SaveAndClosePrompt)),
            "aider" => "bs_run " + Quote("aider --restore-chat-history" + model + " -m " + Quote(SaveAndClosePrompt)),
            _ => throw new ArgumentException("A save turn requires an AI CLI."),
        };
        var turn = $"{Cd(InWsl(tab))} && bs_cli && {SaveTurnMarker(token)} && {ClaudeEnvironment(tab)}{command}";
        if (handoffStep is null) return $"{turn} && bs_done 0 || bs_done $?";
        // Lines instead of ';' (see TabScript); bs_next evals the queued file. The exit code is the save turn's, never the step's.
        return $"{turn} && bs_save_rc=0 || bs_save_rc=$?\n{handoffStep}\nbs_done $bs_save_rc";
    }

    private static string SaveTurnMarker(string token) => $"bs_ev close-save token={Quote(token)}";

    /// <summary>
    /// Sends TERM to the foreground process group of the recorded shell, when it is still that shell (same start time).
    /// The tab log says the CLI started a moment before the CLI becomes the terminal's foreground group (#344), so the
    /// script waits up to <paramref name="waitTenths"/> tenths of a second for a group other than the shell's own. It
    /// exits 0 when there is nothing to stop: the shell is gone, its CLI already ended, or the wait ran out.
    /// With a queued save, retry within the same window because the foreground wrapper may catch TERM before it starts
    /// the CLI (#363). Check the queue after reading the group: the save consumes it before taking the foreground.
    /// </summary>
    internal static string StopTrackedForegroundScript(int pid, long startTime, int waitTenths = 20,
        (TabTrack Track, string Token)? queuedSave = null) => ProcShell + $$"""
bs_stop_next={{Quote(queuedSave is { } save ? $"{save.Track.Dir}/{save.Track.Id}.next" : "")}}
bs_stop_marker={{Quote(queuedSave is { } turn ? SaveTurnMarker(turn.Token) : "")}}
bs_stop_fg() {
  local bs_stat bs_fields g
  bs_stat=$(bs_pstat {{pid}}) || return 0
  bs_stat=${bs_stat##*) }
  read -ra bs_fields <<< "$bs_stat"
  [ "${bs_fields[19]}" = {{startTime}} ] || return 0
  g=${bs_fields[5]}
  if [ -n "$bs_stop_next" ] && ! grep -Fq -- "$bs_stop_marker" "$bs_stop_next" 2>/dev/null; then return 0; fi
  [ "$g" -gt 0 ] && [ "$g" != {{pid}} ] || return 1
  kill -TERM -- -$g 2>/dev/null || true
  [ -z "$bs_stop_next" ]
}
for ((bs_i=0; bs_i<{{waitTenths}}; bs_i++))
do
  bs_stop_fg && exit 0
  sleep 0.1
done
bs_stop_fg || true
""";

    /// <summary>How long <see cref="WakeIdleShellScript"/> waits for the idle child shell before it takes the restart back.</summary>
    internal const int WakeIdleSeconds = 30;

    /// <summary>Exit code of <see cref="WakeIdleShellScript"/> when it took an undelivered restart back.</summary>
    internal const int WakeUndelivered = 3;

    /// <summary>
    /// Wake only the idle child recorded by bs_shell, never a CLI that consumed the queue meanwhile. The child sources
    /// ~/.bashrc before it records itself (seconds on a slow one); a current tab-lib.sh's child also runs a restart
    /// queued meanwhile on its own, and this wait covers tabs of older builds. When the child never becomes idle the
    /// queued command is renamed away (atomic: bs_next either already took it or never will) and the script exits
    /// <see cref="WakeUndelivered"/>, so the restart is reported instead of silently lost or run late.
    /// The child records itself before readline waits for input, and bash only notes a HUP that arrives in between (#122):
    /// it then waits at its prompt as if nothing happened. So the HUP is repeated until the child is gone or the
    /// queue was consumed; a HUP after readline is waiting ends the child at once.
    /// </summary>
    internal static string WakeIdleShellScript(TabTrack track, int seconds = WakeIdleSeconds) => ProcShell + $$"""
bs_next_f={{Quote(track.Dir + "/" + track.Id + ".next")}}
bs_idle_pid=
for ((i=0; i<{{seconds * 20}}; i++))
do
  [ -f "$bs_next_f" ] || exit 0
  # Keep the first complete record: the identity check below must see the same child on every repeat.
  [ -n "$bs_idle_pid" ] || { read -r bs_p bs_s 2>/dev/null < "$bs_next_f.idle" && bs_idle_pid=$bs_p bs_idle_start=$bs_s; }
  if [ -n "$bs_idle_pid" ]
  then
    bs_stat=$(bs_pstat $bs_idle_pid) || exit 0
    bs_stat=${bs_stat##*) }
    read -ra bs_fields <<< "$bs_stat"
    [ "${bs_fields[19]}" = "$bs_idle_start" ] || exit 0
    kill -HUP -- -$bs_idle_pid 2>/dev/null || true
  fi
  sleep 0.05
done
mv -f "$bs_next_f" "$bs_next_f.undelivered" 2>/dev/null || exit 0
rm -f "$bs_next_f.undelivered"
exit {{WakeUndelivered}}
""";

    /// <summary>Runs <see cref="WakeIdleShellScript"/>; false when the restart was not delivered and has been taken back.</summary>
    internal static bool WakeIdleShell(TabTrack track, string wslDistro, int seconds = WakeIdleSeconds)
    {
        using var p = StartTabControl(WakeIdleShellScript(track, seconds), wslDistro);
        if (!p.WaitForExit((seconds + 15) * 1000)) { p.Kill(); throw new IOException("Tab control timed out."); }
        if (p.ExitCode == WakeUndelivered) return false;
        if (p.ExitCode != 0) throw new IOException("Tab control failed.");
        return true;
    }

    /// <summary>How long a clean close lets the tab's commands end after TERM before they are killed (#617).</summary>
    internal const int CloseChildMilliseconds = 2000;

    /// <summary>How long a clean close lets the tab's shell run its exit trap after HUP before it is killed (#617).</summary>
    internal const int CloseShellMilliseconds = 3000;

    /// <summary>The bounds of a close without a clean-exit handler: the shell is stopped, not asked.</summary>
    internal const int ForcedCloseMilliseconds = 200;

    /// <summary>
    /// Only the recorded shell and its descendants are closed, never the terminal server or another tab. Each step polls
    /// until its processes are gone (a zombie counts as gone) and escalates to KILL only at its bound, so a loaded
    /// machine does not turn a clean close into a SIGKILL (#617). A clean close allows
    /// <see cref="CloseChildMilliseconds"/> + <see cref="CloseShellMilliseconds"/>, well inside
    /// <see cref="WaitTabControl"/>'s limit.
    /// </summary>
    public static string CloseTabScript(int shellPid, long startTime, bool exitCleanly = false, string? idleFile = null) => ProcShell + $$"""
bs_close_ids=()
bs_start() {
  local stat
  local -a fields
  stat=$(bs_pstat $1) || return 1
  stat=${stat##*) }
  read -ra fields <<< "$stat"
  printf '%s' "${fields[19]}"
}
[ "$(bs_start {{shellPid}})" = {{startTime}} ] || exit 0
bs_collect() {
  local c st
  for c in $(bs_kids $1)
  do
    bs_collect "$c"
  done
  st=$(bs_start "$1")
  [ -z "$st" ] || bs_close_ids+=("$1:$st")
}
for c in $(bs_kids {{shellPid}})
do
  bs_collect "$c"
done
# A finished CLI's idle child is interactive bash and ignores TERM. Verify its
# recorded identity against this tab's descendants before waking it with HUP.
bs_hangup_idle() {
  local idle started item
  [ -n "$1" ] && read -r idle started 2>/dev/null < "$1" || return 1
  for item in "${bs_close_ids[@]}"
  do
    [ "$item" = "$idle:$started" ] || continue
    [ "$(bs_start "$idle")" = "$started" ] || return 1
    kill -HUP "$idle" 2>/dev/null
    return $?
  done
  return 1
}
bs_idle_hung_up=
if [ "$(bs_start {{shellPid}})" = {{startTime}} ]
then
  if bs_hangup_idle {{Quote(idleFile ?? "")}}
  then
    bs_idle_hung_up=1
  else
    {{(exitCleanly ? $"kill -USR1 {shellPid} 2>/dev/null || true" : ":")}}
    (
      {{StopTrackedForegroundScript(shellPid, startTime, waitTenths: 0)}}
    ) || true
  fi
fi
bs_signal() {
  local item p st
  for item in "${bs_close_ids[@]}"
  do
    p=${item%:*}
    st=${item#*:}
    if [ "$(bs_start "$p")" = "$st" ]
    then
      kill -"$1" "$p" 2>/dev/null || true
    fi
  done
}
# bs_alive <pid> <start>: the process still runs (an exited zombie or a reused PID does not).
bs_alive() {
  local stat
  local -a fields
  stat=$(bs_pstat $1) || return 1
  stat=${stat##*) }
  read -ra fields <<< "$stat"
  [ "${fields[19]}" = "$2" ] && [ "${fields[0]}" != Z ] && [ "${fields[0]}" != X ]
}
bs_any_alive() {
  local item
  for item in "${bs_close_ids[@]}"
  do
    bs_alive "${item%:*}" "${item#*:}" && return 0
  done
  return 1
}
# bs_wait <ms> <command...>: poll until the command fails (what it waits for is gone); 1 when the bound passed first.
# The wall clock bounds the wait; without EPOCHREALTIME the step count does (at least <ms>, sleeps alone).
bs_wait() {
  local ms=$1 i now end
  shift
  now=${EPOCHREALTIME/[.,]/}
  end=$(( ${now:-0} / 1000 + ms ))
  for ((i=0; i<ms/25; i++))
  do
    "$@" || return 0
    now=${EPOCHREALTIME/[.,]/}
    [ -z "$now" ] || (( now / 1000 < end )) || break
    sleep 0.05
  done
  ! "$@"
}
[ -n "$bs_idle_hung_up" ] || bs_signal TERM
bs_wait {{(exitCleanly ? CloseChildMilliseconds : ForcedCloseMilliseconds)}} bs_any_alive || true
bs_signal KILL
# A completed CLI may create its idle shell after the first collection. Wake that
# verified descendant too, so the parent's pending clean-close trap can run.
if [ "$(bs_start {{shellPid}})" = {{startTime}} ]
then
  for c in $(bs_kids {{shellPid}})
  do
    bs_collect "$c"
  done
  bs_signal HUP
fi
if [ "$(bs_start {{shellPid}})" = {{startTime}} ]
then
  kill -HUP {{shellPid}} 2>/dev/null || true
fi
if ! bs_wait {{(exitCleanly ? CloseShellMilliseconds : ForcedCloseMilliseconds)}} bs_alive {{shellPid}} {{startTime}}
then
  bs_signal KILL
  if [ "$(bs_start {{shellPid}})" = {{startTime}} ]
  then
    kill -KILL {{shellPid}} 2>/dev/null || true
  fi
fi
""";

    internal static Process StartTabControl(string script, string wslDistro)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("wsl.exe") { ArgumentList = { "-d", wslDistro, "-e", "bash", "-c", script } }
            : new ProcessStartInfo("bash") { ArgumentList = { "-c", script } };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return Process.Start(psi) ?? throw new IOException("Could not start tab control.");
    }

    internal static void WaitTabControl(Process p)
    {
        if (!p.WaitForExit(10000)) { p.Kill(); throw new IOException("Tab control timed out."); }
        if (p.ExitCode != 0) throw new IOException("Tab control failed.");
    }

    internal static void RunTabControl(string script, string wslDistro)
    {
        using var p = StartTabControl(script, wslDistro);
        WaitTabControl(p);
    }

    /// <summary>A logging call that can neither fail the chain nor print "command not found".</summary>
    private static string Hook(string call) => $"({call} 2>/dev/null || true)";

    public static string Validate(IEnumerable<TabConfig> tabs)
    {
        foreach (var t in tabs.Where(t => t.Enabled))
        {
            if (!Catalog.IsSafeModel(t.Model)) return Loc.Format("err.model", t.Name, t.Model);
            if (!string.IsNullOrWhiteSpace(t.Effort) && !Catalog.IsSafeEffort(t.Effort)) return Loc.Format("err.effort", t.Name, t.Effort);
            if (t.Directory.IndexOfAny([';', '\n', '\r']) >= 0) return Loc.Format("err.directory", t.Name);
            if (t.Name.Contains(';')) return Loc.Format("err.name", t.Name);
            if (Accounts.IsMissing(t)) return Loc.Format("err.account", t.Name, Loc.Display("llm", t.Llm));
            if (t.AccountDirectory is { } dir && !Accounts.IsValidDirectory(dir)) return Loc.Format("err.accountDirectory", t.Name, dir);
        }
        return "";
    }

    /// <summary>First prompt for the "Install" link in a project without the orchestra, in the UI language. No ';' (see TabScript).</summary>
    public static string InstallOrkesterPrompt => Loc.Get("prompt.install");

    /// <summary>
    /// Starts the terminal; returns an error text in the UI language, or "" on success.
    /// <paramref name="track"/> gives each tab its status log; <paramref name="window"/> is the
    /// Windows Terminal window to open in ("new", or a session's name so restarts join it).
    /// </summary>
    /// <paramref name="hidden"/>: start in a windowless PTY host (#809).
    public static string Launch(AppConfig cfg, string? prompt = null, Func<TabConfig, TabTrack?>? track = null, string window = "new", bool resume = false, bool hidden = false) =>
        Launch(cfg, OpenTerminal, prompt, track, window, resume, hidden);

    /// <summary>One terminal start: the enabled tabs and how to open them; <paramref name="Hidden"/> uses the embedded terminal only.</summary>
    internal sealed record TerminalRequest(AppConfig Config, IReadOnlyList<TabConfig> Tabs, string? Prompt,
        IReadOnlyList<TabTrack?> Tracks, string Window, bool Resume, bool Hidden = false);

    /// <summary>
    /// Opens the terminal for every Launch. The test assembly replaces it with a recorder, so a test that reaches
    /// Start or Restart never opens real terminal windows (each one running a CLI) on the developer's desktop.
    /// </summary>
    internal static Action<TerminalRequest> OpenTerminal { get; set; } = OpenRealTerminal;

    internal static void OpenRealTerminal(TerminalRequest r)
    {
        if (OperatingSystem.IsWindows()) LaunchWindowsTerminal(r.Tabs, r.Config.WslDistro, r.Prompt, r.Tracks, r.Window, r.Config.ZoomPercent, r.Resume, r.Hidden);
        else if (OperatingSystem.IsMacOS()) LaunchMac(r.Tabs, r.Prompt, r.Tracks, r.Resume, r.Hidden);
        else LaunchLinux(r.Tabs, r.Config.LinuxTerminal, r.Prompt, r.Tracks, r.Config.ZoomPercent, r.Resume, r.Window != "new", r.Hidden);
    }

    internal static string Launch(AppConfig cfg, Action<TerminalRequest> open, string? prompt = null,
        Func<TabConfig, TabTrack?>? track = null, string window = "new", bool resume = false, bool hidden = false)
    {
        var tabs = TabGroups.Flatten(cfg.Tabs).Where(t => t.Enabled).ToList();
        if (tabs.Count == 0) return Loc.Get("err.noTab");
        var error = Validate(tabs);
        if (error != "") return error;
        try
        {
            var tracks = tabs.Select(t => track?.Invoke(t)).ToList();
            open(new TerminalRequest(cfg, tabs, prompt, tracks, window, resume, hidden));
            return "";
        }
        catch (Exception e)
        {
            return Loc.Format("err.launch", e.Message);
        }
    }

    /// <summary>The wt.exe arguments, exposed for --dry-run.</summary>
    public static List<string> WindowsTerminalArgs(IReadOnlyList<TabConfig> tabs, string distro, string? prompt = null,
        IReadOnlyList<TabTrack?>? tracks = null, string window = "new", int zoomPercent = 0, bool resume = false)
    {
        // The private profile closes BoosterAI's tabs after either normal exit or force; zoom is optional.
        string[] profile = ["-p", ZoomProfileName];
        var a = new List<string> { "-w", window };
        for (var i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            if (a.Count > 2) a.Add(";");
            // A raw '"' anywhere in the wt.exe command line breaks every later argument (#124); the title shows a typographic one.
            // No --suppressApplicationTitle (#281): it also blocks the title BoosterAI sets after a rename. The tab script and the
            // status poll keep the name instead (#66, #86), and Claude Code is told not to set titles.
            a.AddRange(["new-tab", .. profile, "--title", t.Name.Replace('"', '\u201D'), "--tabColor", string.IsNullOrWhiteSpace(t.Color) ? Catalog.Themes[0].Colors[0] : t.Color,
                "wsl.exe", "-d", distro, "--exec", "bash", "-lic", TabScript(InWsl(t), prompt, tracks?[i], resume)]);
        }
        a.AddRange([";", "focus-tab", "-t", "0"]);
        return a;
    }

    /// <summary>The zoom levels offered in Settings, in percent; 0 = terminal default.</summary>
    public static readonly IReadOnlyList<int> ZoomChoices = [0, 50, 60, 70, 80, 90, 110, 125, 150, 175, 200];

    public const string ZoomProfileName = "BoosterAI";
    private const string ZoomProfileGuid = "{b005e57a-2a27-4c00-9a0e-5b0057a27001}";
    /// <summary>Windows Terminal's built-in default font size in points; Windows zoom is a percentage of it.</summary>
    private const double WtDefaultPoints = 12;

    private static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Only BoosterAI's hidden profile: always close on exit, and override font size only for explicit zoom.</summary>
    public static string ZoomFragmentJson(int zoomPercent) =>
        "{\n  \"profiles\": [\n    {\n      \"name\": \"" + ZoomProfileName + "\",\n      \"guid\": \"" + ZoomProfileGuid +
        "\",\n      \"hidden\": true,\n      \"closeOnExit\": \"always\""
        + (zoomPercent > 0 ? ",\n      \"font\": { \"size\": " + Num(WtDefaultPoints * zoomPercent / 100) + " }" : "")
        + "\n    }\n  ]\n}\n";

    /// <summary>%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\BoosterAI\boosterai.json, scoped to this app's profile.</summary>
    public static string ZoomFragmentPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Windows Terminal", "Fragments", "BoosterAI", "boosterai.json");

    /// <summary>Writes the private profile for every launch; default zoom inherits font settings. True when changed.</summary>
    private static bool SyncZoomFragment(int zoomPercent)
    {
        LegacyNames.RemoveOldFragment(LegacyNames.OldFragmentDir);
        var json = ZoomFragmentJson(zoomPercent);
        if (File.Exists(ZoomFragmentPath) && File.ReadAllText(ZoomFragmentPath) == json) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(ZoomFragmentPath)!);
        File.WriteAllText(ZoomFragmentPath, json);
        return true;
    }

    // Serializes fragment writes and reloads between a launch and ApplyZoom; _wantedZoom is the latest choice.
    private static readonly object ZoomLock = new();
    private static int _wantedZoom;

    /// <summary>
    /// Windows: writes the profile for a zoom chosen in Settings at once and makes a running Windows Terminal reload
    /// it, so the open BoosterAI tabs and the CLIs restarted in them follow without a new Start (#61). In the background.
    /// </summary>
    public static void ApplyZoom(int zoomPercent) => RequestZoom(zoomPercent, false);

    /// <summary>App startup also refreshes already-open tabs when the fragment is unchanged.</summary>
    public static void RestoreZoomOnStartup(int zoomPercent) => RequestZoom(zoomPercent, true);

    /// <summary>The test assembly records requests instead of changing the user's live terminal font.</summary>
    internal static Action<int, bool> RequestZoom { get; set; } = QueueZoom;

    private static void QueueZoom(int zoomPercent, bool restore)
    {
        if (!OperatingSystem.IsWindows()) return;
        Volatile.Write(ref _wantedZoom, zoomPercent);
        Task.Run(() =>
        {
            try
            {
                WithZoomProfileLock(() => ZoomRefresh.Apply(restore && WindowsTerminalRunning(),
                    () => restore ? ConfigStore.TryRead()?.ZoomPercent ?? Volatile.Read(ref _wantedZoom) : Volatile.Read(ref _wantedZoom),
                    SyncZoomFragment, ReloadRunningWindowsTerminal));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next startup/choice retries */ }
        });
    }

    private static void WithZoomProfileLock(Action update)
    {
        lock (ZoomLock)
        {
            // Multiple app instances share one fragment. A launch must not read another instance's temporary pulse.
            using var gate = new Mutex(false, @"Local\BoosterAI.ZoomProfile");
            var owned = false;
            try
            {
                try { owned = gate.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) throw new IOException(Loc.Get("err.fontProfileBusy"));
                update();
            }
            finally { if (owned) gate.ReleaseMutex(); }
        }
    }

    private static bool WindowsTerminalRunning()
    {
        var processes = Process.GetProcessesByName("WindowsTerminal");
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    /// <summary>settings.json of Windows Terminal (Store, Preview and unpackaged installs).</summary>
    private static IEnumerable<string> WtSettingsFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(local, "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(local, "Packages", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(local, "Microsoft", "Windows Terminal", "settings.json"),
        }.Where(File.Exists);
    }

    /// <summary>
    /// The settings.json content with one trailing newline added, or removed again if the last nudge added it.
    /// A running Windows Terminal reads fragments only when it (re)loads settings, and it reloads only when
    /// settings.json changes; whitespace after the closing brace changes nothing else.
    /// </summary>
    public static byte[] NudgedSettings(byte[] settings) =>
        settings.Length >= 2 && settings[^1] == '\n' && settings[^2] == '\n' ? settings[..^1] : [.. settings, (byte)'\n'];

    /// <summary>Makes a running Windows Terminal reload its settings, so a new zoom fragment applies to the tabs about to open.</summary>
    private static void ReloadRunningWindowsTerminal()
    {
        if (!WindowsTerminalRunning()) return;
        var nudged = false;
        foreach (var file in WtSettingsFiles())
        {
            try { File.WriteAllBytes(file, NudgedSettings(File.ReadAllBytes(file))); nudged = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // The reload is asynchronous; without the wait the new tabs can still get the old profile set.
        if (nudged) Thread.Sleep(2000);
    }

    /// <summary>Terminal arguments that apply the zoom, or none where the terminal has no such option.</summary>
    public static string[] LinuxZoomArgs(string term, int zoomPercent)
    {
        if (zoomPercent <= 0) return [];
        var f = zoomPercent / 100.0;
        return term switch
        {
            "gnome-terminal" => [$"--zoom={Num(f)}"],
            "kitty" => ["-o", $"font_size={Num(11 * f)}"],
            // --config is a global option, so it goes before "start".
            "wezterm" => ["--config", $"font_size={Num(12 * f)}"],
            _ => [],
        };
    }

    /// <summary>The tab as its WSL shell sees it: a Windows folder becomes /mnt/c/… or /home/….</summary>
    internal static TabConfig InWsl(TabConfig t) => new()
    {
        Name = t.Name, Color = t.Color, ColorIndex = t.ColorIndex, Enabled = t.Enabled,
        CompactTokens = t.CompactTokens, Account = t.Account, AccountDirectory = t.AccountDirectory, Id = t.Id, Llm = t.Llm, Model = t.Model, Advisor = t.Advisor, Orkester = t.Orkester, Command = t.Command, CommandArgs = t.CommandArgs, NonInteractive = t.NonInteractive, Directory = PathMapping.ToWslPath(t.Directory), Script = t.Script, Prompt = t.Prompt, ResumeSession = t.ResumeSession,
    };

    // A watcher cannot hide Windows Terminal before its first frame. Run the existing
    // PTY host inside WSL directly, with no Windows console or placement bootstrap.
    internal static List<ProcessStartInfo> HiddenWslStarts(IReadOnlyList<TabConfig> tabs, string distro,
        string? prompt, IReadOnlyList<TabTrack?> tracks, bool resume)
    {
        if (tracks.Count != tabs.Count || tracks.Any(t => t is null))
            throw new InvalidOperationException(Loc.Get("err.wslTrack"));
        return [.. HeadlessCommands(tabs.Select(InWsl).ToList(), prompt, tracks, resume).Select(call =>
        {
            var psi = new ProcessStartInfo("wsl.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-d", distro, "--exec", call.Exe }.Concat(call.Args))
                psi.ArgumentList.Add(arg);
            return psi;
        })];
    }

    // Run alongside the WSL probe on a worker thread. Single-tab starts return
    // to the UI thread to launch and must never wait for a Python process there.
    internal static bool WslHostReady(string distro, bool hidden)
    {
        if (!hidden || !OperatingSystem.IsWindows() || OpenTerminal != OpenRealTerminal) return true;
        var check = WslHealth.Run(Prerequisites.Hidden("wsl.exe",
            ["-d", distro, "--exec", "python3", "-I", "-c", "import pty, termios, fcntl"]), WslHealth.ProbeLimit);
        return check.Started && !check.TimedOut && check.ExitCode == 0;
    }

    private static void LaunchWindowsTerminal(IReadOnlyList<TabConfig> tabs, string distro, string? prompt,
        IReadOnlyList<TabTrack?> tracks, string window, int zoomPercent, bool resume, bool hidden)
    {
        if (hidden)
        {
            var starts = HiddenWslStarts(tabs, distro, prompt, tracks, resume);
            foreach (var start in starts)
            {
                using var host = Process.Start(start) ?? throw new InvalidOperationException(Loc.Format("err.processFailed", start.FileName));
            }
            return;
        }
        WithZoomProfileLock(() => { if (SyncZoomFragment(zoomPercent)) ReloadRunningWindowsTerminal(); });
        var psi = new ProcessStartInfo("wt.exe") { UseShellExecute = false };
        // Reusing a tracked window only adds tabs; restore placement only when opening a new one.
        if (window is "new" or "-1") window = "BoosterAI-" + Guid.NewGuid().ToString("N");
        var watch = TerminalPlacement.Prepare(window, hide: hidden);
        var args = WindowsTerminalArgs(tabs, distro, prompt, tracks, window, zoomPercent, resume);
        if (watch is not null) args = TerminalPlacement.WithBootstrap(args, watch);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi);
    }

    /// <summary>"auto" tries the rest in this order. Ptyxis is first: it is the default on Ubuntu 25.10+ and Fedora.</summary>
    public static readonly IReadOnlyList<string> LinuxTerminals =
        ["auto", "ptyxis", "gnome-terminal", "konsole", "xfce4-terminal", "kitty", "wezterm", "x-terminal-emulator", "xterm"];

    /// <summary>
    /// One terminal process to start; <paramref name="SettleAfter"/> = give it a moment to open its window before the next one.
    /// With a <paramref name="BusName"/> the wait is for the terminal's single-instance D-Bus name instead (see WaitForInstance).
    /// </summary>
    public sealed record TermCall(string Exe, IReadOnlyList<string> Args, bool SettleAfter = false, string? BusName = null);

    /// <summary>Ptyxis' application id, which it owns on the session bus while an instance runs.</summary>
    public const string PtyxisBusName = "org.gnome.Ptyxis";

    /// <summary>
    /// The terminal processes that open the tabs, in order; used by Start and --dry-run.
    /// gnome-terminal and xfce4-terminal take every tab in ONE call (--window, then --tab groups), so all tabs share one
    /// window even when BoosterAI is not started from that terminal. Ptyxis needs one call per tab, later calls joining the window the first opened.
    /// Konsole uses isolated instances; the remaining terminals also use one window per tab.
    /// <paramref name="ptyxisRestores"/> true means these calls start Ptyxis and it restores its saved session, see the ptyxis case.
    /// </summary>
    /// <remarks><paramref name="headless"/> (#566): the terminal is hidden, so no terminal emulator opens; see <see cref="HeadlessCommands"/>.</remarks>
    public static List<TermCall> LinuxCommands(IReadOnlyList<TabConfig> tabs, string term, string? prompt,
        IReadOnlyList<TabTrack?> tracks, int zoomPercent, bool ptyxisRestores = false, bool resume = false, bool headless = false)
    {
        if (headless) return HeadlessCommands(tabs, prompt, tracks, resume);
        var zoom = LinuxZoomArgs(term, zoomPercent);
        // --command / -e take ONE string that the terminal splits like a shell.
        string Cmd(int i) => "bash -lic " + Quote(TabScript(tabs[i], prompt, tracks[i], resume));
        var calls = new List<TermCall>();
        switch (term)
        {
            case "gnome-terminal" or "xfce4-terminal":
                // gnome-terminal: --zoom before the first --window is the default for every tab.
                // -- / -x must be last in the whole call, so each tab uses --command.
                var a = new List<string>(zoom);
                for (var i = 0; i < tabs.Count; i++)
                    a.AddRange([i == 0 ? "--window" : "--tab", $"--title={tabs[i].Name}", $"--command={Cmd(i)}"]);
                calls.Add(new TermCall(term, a));
                break;
            case "ptyxis":
                // --tab joins the active window; Ptyxis has no zoom option. Each call waits until the instance has
                // handled the previous one (BusName), so the tabs keep their order and the first call owns the instance.
                // A new window uses --tab-with-profile=default together with --new-window; without a profile option,
                // Ptyxis enters single-terminal mode, which hides the tab bar and makes every later --tab invisible.
                // A cold start normally restores the saved session (restore-session) first; LaunchLinux turns that off
                // for the start (see SuppressPtyxisRestore). When it cannot, the restored windows take the active window
                // from the new one, so the first tab also uses --tab: the tabs then at least join a restored window.
                for (var i = 0; i < tabs.Count; i++)
                {
                    List<string> args = i == 0 && !ptyxisRestores
                        ? ["--tab-with-profile=default", "--new-window", "-T", tabs[i].Name, "-x", Cmd(i)]
                        : ["--tab", "-T", tabs[i].Name, "-x", Cmd(i)];
                    calls.Add(new TermCall(term, args, i == 0, PtyxisBusName));
                }
                break;
            default:
                for (var i = 0; i < tabs.Count; i++)
                {
                    string[] shell = ["bash", "-lic", TabScript(tabs[i], prompt, tracks[i], resume)];
                    string[] args = term switch
                    {
                        "konsole" => ["--separate", "--new-tab", "-p", $"tabtitle={tabs[i].Name}", "-e", .. shell],
                        "kitty" => ["--title", tabs[i].Name, .. shell],
                        "wezterm" => ["start", "--", .. shell],
                        _ => ["-T", tabs[i].Name, "-e", .. shell],
                    };
                    calls.Add(new TermCall(term, [.. zoom, .. args], term == "konsole" && i == 0));
                }
                break;
        }
        return calls;
    }

    /// <summary>
    /// A closed-tab restart cannot safely target the session window with these CLIs. Explicitly
    /// fall back to fresh windows; Ptyxis, GNOME and Xfce group this batch in one fresh window.
    /// Konsole uses separate instances because --new-tab otherwise targets an unrelated instance.
    /// </summary>
    public static List<TermCall> LinuxRestartCommands(IReadOnlyList<TabConfig> tabs, string term, string? prompt,
        IReadOnlyList<TabTrack?> tracks, int zoomPercent, bool resume = false, bool headless = false) =>
        // Restored Ptyxis windows are not verified session targets either: always request a fresh one.
        LinuxCommands(tabs, term, prompt, tracks, zoomPercent, ptyxisRestores: false, resume: resume, headless: headless);

    /// <summary>The size a hidden tab's terminal has until the embedded terminal view holds one (#566): columns, rows.</summary>
    public const int HeadlessColumns = 120, HeadlessRows = 40;

    /// <summary>
    /// The hidden tab's host (#566): Linux has no Windows Terminal window to hide, and Wayland lets no app hide another's window,
    /// so with the terminal hidden a tab opens no terminal emulator at all. This Python program gives the tab script a terminal of
    /// its own instead: a pseudo-terminal of <see cref="HeadlessColumns"/> × <see cref="HeadlessRows"/> in a new session, without
    /// a window. Its output is read and dropped (the tab's PTY wrapper mirrors the CLI to tabN.screen, and the embedded terminal
    /// view shows that, types through tabN.term and sets the size there). It ends when the tab's shell ends; a TERM hangs the
    /// shell up, as closing a terminal window would. Its own standard streams go to /dev/null, so nothing ties it to BoosterAI:
    /// the tab keeps running when BoosterAI exits for an update, like a hidden Windows Terminal window (#393).
    /// </summary>
    internal const string HeadlessHost = """
        import os, sys, pty, fcntl, termios, struct, signal
        null = os.open(os.devnull, os.O_RDWR)
        for fd in (0, 1, 2):
            os.dup2(null, fd)
        # wsl.exe already starts the host as session leader. Exiting that
        # process would tear down the new session before its PTY is ready.
        if "WSL_DISTRO_NAME" not in os.environ or os.getsid(0) != os.getpid():
            try:
                os.setsid()
            except OSError:
                if os.fork():
                    os._exit(0)
                os.setsid()
        pid, master = pty.fork()
        if pid == 0:
            fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", ROWS, COLS, 0, 0))
            os.execvp(sys.argv[1], sys.argv[1:])
        def stop(*_):
            try:
                os.kill(pid, signal.SIGHUP)
            except OSError:
                pass
        signal.signal(signal.SIGTERM, stop)
        signal.signal(signal.SIGHUP, stop)
        while True:
            try:
                if not os.read(master, 65536):
                    break
            except InterruptedError:
                continue
            except OSError:
                break
        try:
            os.waitpid(pid, 0)
        except OSError:
            pass
        """;

    /// <summary>One <see cref="HeadlessHost"/> per tab (#566): python3 -I -c host bash -lic script; no terminal, no window.</summary>
    public static List<TermCall> HeadlessCommands(IReadOnlyList<TabConfig> tabs, string? prompt, IReadOnlyList<TabTrack?> tracks, bool resume = false)
    {
        var host = HeadlessHost.Replace("ROWS", HeadlessRows.ToString(CultureInfo.InvariantCulture))
            .Replace("COLS", HeadlessColumns.ToString(CultureInfo.InvariantCulture));
        return [.. tabs.Select((t, i) => new TermCall("python3", ["-I", "-c", host, "bash", "-lic", TabScript(t, prompt, tracks[i], resume)]))];
    }

    /// <summary>
    /// Whether a hidden start opens its tabs without a terminal (#566 on Linux, #635 on macOS): it needs python3, which the tab
    /// script also uses. On macOS /usr/bin/python3 is only a stub until the Command Line Tools are installed (it offers to
    /// install them instead of running), so there it counts only with the tools or with another python3 earlier on PATH.
    /// </summary>
    internal static bool CanRunHeadless() =>
        HeadlessPythonUsable(OperatingSystem.IsMacOS(), WhichOnPath("python3"), OperatingSystem.IsMacOS() && MacDeveloperToolsInstalled());

    /// <summary>The pure part of <see cref="CanRunHeadless"/>: <paramref name="python3"/> is the first python3 on PATH (null: none).</summary>
    internal static bool HeadlessPythonUsable(bool macOS, string? python3, bool developerTools) =>
        python3 is not null && (!macOS || python3 != MacPythonStub || developerTools);

    /// <summary>macOS's python3 shim, which runs the Command Line Tools' python3 once they are installed.</summary>
    internal const string MacPythonStub = "/usr/bin/python3";

    private static bool MacDeveloperToolsInstalled() =>
        File.Exists("/Library/Developer/CommandLineTools/usr/bin/python3")
        || File.Exists("/Applications/Xcode.app/Contents/Developer/usr/bin/python3");

    /// <summary>Starts one windowless PTY host per tab (<see cref="HeadlessCommands"/>), on Linux and macOS.</summary>
    private static void StartHeadless(IReadOnlyList<TabConfig> tabs, string? prompt, IReadOnlyList<TabTrack?> tracks, bool resume)
    {
        foreach (var call in HeadlessCommands(tabs, prompt, tracks, resume))
        {
            using var hproc = Process.Start(HeadlessStartInfo(call))
                ?? throw new InvalidOperationException(Loc.Format("err.processFailed", call.Exe));
        }
    }

    /// <summary>
    /// The process of one <see cref="HeadlessCommands"/> call. On macOS its environment carries the login shell's PATH
    /// (#653, <see cref="MacShellPath"/>): an app started from Dock or Finder has only launchd's PATH, and bash -l never
    /// reads the zsh files that add Homebrew or ~/.local/bin. python3 -I passes the environment on to the tab's shell.
    /// </summary>
    internal static ProcessStartInfo HeadlessStartInfo(TermCall call)
    {
        var psi = new ProcessStartInfo(call.Exe) { UseShellExecute = false };
        foreach (var a in call.Args) psi.ArgumentList.Add(a);
        return MacShellPath.Apply(psi);
    }

    private static void LaunchLinux(IReadOnlyList<TabConfig> tabs, string preferred, string? prompt,
        IReadOnlyList<TabTrack?> tracks, int zoomPercent, bool resume, bool joinExisting, bool hidden = false)
    {
        if (hidden && CanRunHeadless())
        {
            StartHeadless(tabs, prompt, tracks, resume);
            return;
        }
        var term = preferred != "auto" ? preferred
            : LinuxTerminals.Skip(1).FirstOrDefault(OnPath)
              ?? throw new InvalidOperationException(Loc.Get("err.noTerminal"));
        // Without gdbus the state is unknown: assume a running instance, the --new-window behaviour.
        var coldPtyxis = term == "ptyxis" && BusNameOwned(PtyxisBusName) == false;
        using var restore = coldPtyxis ? SuppressPtyxisRestore() : null;
        var calls = joinExisting
            ? LinuxRestartCommands(tabs, term, prompt, tracks, zoomPercent, resume)
            : LinuxCommands(tabs, term, prompt, tracks, zoomPercent, coldPtyxis && restore is null, resume);
        foreach (var call in calls)
        {
            var psi = new ProcessStartInfo(call.Exe) { UseShellExecute = false };
            foreach (var a in call.Args) psi.ArgumentList.Add(a);
            var ownedBefore = call.BusName is not null && BusNameOwned(call.BusName) == true;
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException(Loc.Format("err.processFailed", call.Exe));
            if (call.BusName is not null && OnPath("gdbus"))
            {
                var ready = WaitForInstance(() => proc.HasExited, () => BusNameOwned(call.BusName) == true, ownedBefore,
                    TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
                if (!ready) throw new InvalidOperationException(Loc.Format("err.terminalTimeout", call.Exe));
                if (proc.HasExited && proc.ExitCode != 0)
                    throw new InvalidOperationException(Loc.Format("err.tabFailed", call.Exe, proc.ExitCode));
            }
            else if (call.SettleAfter) Thread.Sleep(600);
        }
        // The new instance reads the setting while it handles the first call; a single call is not waited for that long.
        if (restore is not null) Thread.Sleep(1000);
    }

    /// <summary>One macOS tab (#618): the .command file to write and the call that opens it in Terminal.</summary>
    public sealed record MacTab(string File, string Content, TermCall Open);

    /// <summary>
    /// The macOS preview's tabs (#618): each tab's script goes into an executable .command file, which
    /// <c>open -a Terminal</c> opens in a new Terminal window (Terminal has no command-line option for a command or a
    /// title). The file runs the same <c>bash -lic</c> tab script as Linux, in the tab's session directory when it has
    /// one, else in <paramref name="fallbackDir"/>. Used by Start and --dry-run. Terminal runs the file from the user's
    /// login shell (zsh by default, with .zprofile and .zshrc), so the tab already gets that shell's PATH (#653).
    /// </summary>
    public static List<MacTab> MacCommands(IReadOnlyList<TabConfig> tabs, string? prompt, IReadOnlyList<TabTrack?> tracks,
        string fallbackDir, bool resume = false)
    {
        var result = new List<MacTab>();
        for (var i = 0; i < tabs.Count; i++)
        {
            var dir = tracks[i]?.Dir ?? fallbackDir;
            var name = (tracks[i]?.Id ?? "tab" + (i + 1)) + "-" + Guid.NewGuid().ToString("N")[..8] + ".command";
            var file = Path.Combine(dir, name);
            var content = "#!/bin/bash\n# " + tabs[i].Name.Replace('\n', ' ').Replace('\r', ' ') + " (BoosterAI)\nrm -f -- " + Quote(file)
                + "\nexec bash -lic " + Quote(TabScript(tabs[i], prompt, tracks[i], resume)) + "\n";
            result.Add(new MacTab(file, content, new TermCall("open", ["-a", "Terminal", file])));
        }
        return result;
    }

    /// <summary>
    /// macOS: with the terminal hidden (#635) each tab runs in the same windowless PTY host as on Linux and BoosterAI's embedded
    /// terminal shows it; otherwise, or without a usable python3, each tab opens in a Terminal window (<see cref="MacCommands"/>).
    /// </summary>
    internal static bool MacStartsHeadless(bool hidden, bool canRunHeadless) => hidden && canRunHeadless;

    private static void LaunchMac(IReadOnlyList<TabConfig> tabs, string? prompt, IReadOnlyList<TabTrack?> tracks, bool resume, bool hidden)
    {
        if (MacStartsHeadless(hidden, CanRunHeadless()))
        {
            StartHeadless(tabs, prompt, tracks, resume);
            return;
        }
        var fallback = Path.Combine(Path.GetTempPath(), "BoosterAI-tabs");
        foreach (var tab in MacCommands(tabs, prompt, tracks, fallback, resume))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tab.File)!);
            File.WriteAllText(tab.File, tab.Content);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tab.File, (UnixFileMode)0b111_000_000);
            var psi = new ProcessStartInfo(tab.Open.Exe) { UseShellExecute = false };
            foreach (var a in tab.Open.Args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Format("err.processFailed", tab.Open.Exe));
            // Terminal opens the windows in the order it gets the files; open returns once it has handed one over.
            if (!proc.WaitForExit(10000)) throw new InvalidOperationException(Loc.Format("err.terminalTimeout", tab.Open.Exe));
            if (proc.ExitCode != 0) throw new InvalidOperationException(Loc.Format("err.tabFailed", tab.Open.Exe, proc.ExitCode));
        }
    }

    /// <summary>
    /// Turns off Ptyxis' restore-session for a cold start and returns what turns it back on, or null when it was off or
    /// gsettings is missing. A restored session reopens the last run's tabs as plain shells, spread over their old windows,
    /// and whichever of those gets focus takes the --tab calls, so the tabs ended up in several windows next to shells
    /// without a CLI. Without the restore the first call's window is the only one, and every tab joins it.
    /// </summary>
    private static IDisposable? SuppressPtyxisRestore()
    {
        if (!OnPath("gsettings") || Gsettings("get", "org.gnome.Ptyxis", "restore-session") != "true") return null;
        if (Gsettings("set", "org.gnome.Ptyxis", "restore-session", "false") is null) return null;
        return new Undo(() => Gsettings("set", "org.gnome.Ptyxis", "restore-session", "true"));
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>Runs gsettings; its trimmed output, or null when it fails.</summary>
    private static string? Gsettings(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("gsettings") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            return p.WaitForExit(2000) && p.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Waits until a single-instance (GApplication) terminal has taken the call, so the next call joins its window.
    /// A remote call (instance already running, <paramref name="ownedBefore"/>) is done when its process exits: the
    /// instance has then handled it. A cold start is done when the new process owns the bus name: later calls are
    /// queued behind its own command line, which opens the window. Returns false on timeout.
    /// </summary>
    public static bool WaitForInstance(Func<bool> exited, Func<bool> owned, bool ownedBefore, TimeSpan timeout, TimeSpan poll)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            if (exited() || (!ownedBefore && owned())) return true;
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(poll);
        }
    }

    /// <summary>Whether <paramref name="name"/> has an owner on the session bus; null when gdbus cannot tell.</summary>
    private static bool? BusNameOwned(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("gdbus") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                         "--method", "org.freedesktop.DBus.NameHasOwner", name })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(2000) || p.ExitCode != 0) return null;
            return output.Contains("true");
        }
        catch (Exception) { return null; }
    }

    public static bool OnPath(string exe) => WhichOnPath(exe) is not null;

    /// <summary>The first <paramref name="exe"/> on PATH, or null.</summary>
    internal static string? WhichOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
            .Where(dir => dir != "").Select(dir => Path.Combine(dir, exe)).FirstOrDefault(File.Exists);

    /// <summary>
    /// A bash single-quoted literal. A double quote is written as the ANSI-C literal $'\x22' between the single-quoted
    /// parts: Windows Terminal wraps a new-tab argument in "…" without escaping embedded double quotes, and wsl.exe then
    /// drops them and splits the rest on whitespace (#124), so nothing sent through wt.exe may contain a raw '"'.
    /// </summary>
    // ';' is encoded like '"': Windows Terminal splits its command line on it, also inside quotes (a start command's arguments, #255).
    internal static string Quote(string s) => "'" + s.Replace("'", "'\\''").Replace("\"", "'$'\\x22''").Replace(";", "'$'\\x3b''") + "'";
}
