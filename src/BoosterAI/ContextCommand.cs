namespace BoosterAI;

/// <summary>
/// The terminal view's Rensa and Sammanfatta buttons type the running agent's commands through the tab's mirror channel (tabN.term).
/// Each button needs a supported command and an open CLI with a mirror. An idle tab gets the command immediately (Rensa after
/// confirmation). On a busy tab the user can wait until idle, interrupt the turn and send now, or cancel.
/// </summary>
public static class ContextCommand
{
    public const string Clear = "/clear";
    public const string Compact = "/compact";
    public const string ClearKind = "clear", CompactKind = "compact";

    /// <summary>
    /// An agent's clear and summarize commands (null when absent), its interrupt key, and the keys that empty its prompt first.
    /// </summary>
    public sealed record Agent(string? Clear, string? Compact, string Interrupt, string EmptyInput, string CommandSuffix = "", string Submit = "\r")
    {
        public string? Command(string kind) => kind switch { ClearKind => Clear, CompactKind => Compact, _ => null };
    }

    /// <summary>For readline-style prompts, Ctrl+E moves to the line end and Ctrl+U deletes back towards the start.</summary>
    public static readonly string EmptyInput = "\u0005" + new string('\u0015', 8);

    private static readonly Agent ClaudeLike = new(Clear, Compact, TerminalKeys.Escape, EmptyInput);
    // The textarea can have lines on both sides of the cursor. Ctrl+K and Ctrl+U
    // alternately delete text to the line boundary and the newline. Ctrl+C can
    // quit Codex when the draft is empty.
    private static readonly Agent CodexLike = new("/new", Compact, TerminalKeys.Escape,
        new string('\u000b', 32) + new string('\u0015', 32));
    private static readonly Agent PythonInterpreter = new("%reset", null, "\u0003", EmptyInput);

    private static readonly IReadOnlyDictionary<string, Agent> Agents = new Dictionary<string, Agent>
    {
        ["claude"] = ClaudeLike,
        ["agy"] = ClaudeLike,
        ["codex"] = CodexLike,
        ["aider"] = new(Clear, null, "\u0003", EmptyInput),
        ["interpreter"] = CodexLike,
        // Textual: Ctrl+A selects the draft, Backspace deletes it, and a trailing space closes the autocomplete popup.
        // Enter submits in single-line mode and Ctrl+J submits in multiline mode. Empty submissions are ignored.
        ["openhands"] = new("/new", "/condense", TerminalKeys.Escape, "\u0001\u007f", " ", "\r\n"),
    };

    /// <summary>The table's entry for an agent; null for the shell and unknown agents.</summary>
    public static Agent? AgentOf(string? llm, string? interpreterGeneration = null) =>
        llm == "interpreter" && interpreterGeneration != "standalone"
            ? interpreterGeneration == "python" ? PythonInterpreter : null
            : llm is not null && Agents.TryGetValue(llm, out var agent) ? agent : null;

    /// <summary>Agents that take at least one of the commands interactively from the terminal view (#415, #422).</summary>
    public static bool Supports(string? llm) => llm is not null && Agents.ContainsKey(llm);

    /// <summary>The command a kind types for <paramref name="llm"/> (<see cref="ClearKind"/> or <see cref="CompactKind"/>); null when it has none.</summary>
    public static string? CommandFor(string? llm, string kind, string? interpreterGeneration = null) =>
        AgentOf(llm, interpreterGeneration)?.Command(kind);

    /// <summary>Why a command cannot be typed at all; <see cref="None"/> when it can (now or after the question).</summary>
    public enum Block { None, Unsupported, Exited, Closing, NoPty, InterpreterUnknown }

    /// <summary>The answer to the question a click on a busy tab asks.</summary>
    public enum Choice { WhenIdle, Now, Cancel }

    public static Block Check(TabConfig? launched, TabState state, bool closing, TabLog? log)
    {
        if (launched is null || !Supports(launched.Llm) || StartCommands.RunsOnce(launched)) return Block.Unsupported;
        if (state != TabState.Running || log is { CliExit: not null } or { Exited: true }) return Block.Exited;
        if (closing) return Block.Closing;
        if (log is not { MirrorProtocol: TabMirror.Protocol }) return Block.NoPty;
        if (launched.Llm == "interpreter" && AgentOf(launched.Llm, log.InterpreterGeneration) is null) return Block.InterpreterUnknown;
        return Block.None;
    }

    /// <summary>
    /// The tab is idle as its row in the main window shows it (Ledig): running, its activity idle (claude's hooks, or the output's quiet
    /// when they said nothing, with the CPU check, TabCpu.Combine), no permission prompt and no restart waiting for it. The same test as
    /// the restart that waits for an idle tab (MainViewModel.RestartWhenIdle). Before #398 the buttons also required the log's own
    /// activity to be idle, which a tab whose hooks said nothing yet never has.
    /// </summary>
    public static bool IsIdle(TabState state, Activity activity, bool awaitingApproval, bool pendingRestart) =>
        state == TabState.Running && activity == Activity.Idle && !awaitingApproval && !pendingRestart;

    /// <summary>Whether a click asks first: always for Rensa (it throws the context away), for Sammanfatta only when the tab is busy.</summary>
    public static bool Asks(string kind, bool idle) => kind == ClearKind || !idle;

    /// <summary>The tooltip key for a disabled button.</summary>
    public static string BlockKey(Block block) => block switch
    {
        Block.Unsupported => "terminal.ctx.unsupported",
        Block.Exited => "terminal.ctx.exited",
        Block.Closing => "terminal.ctx.closing",
        Block.NoPty => "terminal.ctx.nopty",
        Block.InterpreterUnknown => "terminal.ctx.interpreter",
        _ => "",
    };

    /// <summary>Enter follows the command after this pause, so the CLI sees a typed command, not a paste (as bs_pty's requests do).</summary>
    public static readonly TimeSpan EnterDelay = TimeSpan.FromMilliseconds(300);
    /// <summary>
    /// After Esc ("Nu"), at most this long for the turn to end before the command is typed. claude logs no Stop hook for an interrupted
    /// turn (checked against a real claude in a pty, #398), so this bound is what usually ends the wait; a log that does turn idle ends it sooner.
    /// </summary>
    public static readonly TimeSpan InterruptSettle = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan InterruptPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Types <paramref name="command"/> into the CLI through <paramref name="keys"/>. An interruption waits for
    /// <paramref name="idle"/> or <see cref="InterruptSettle"/> before typing. The submission follows after <see cref="EnterDelay"/>.
    /// </summary>
    public static async Task Type(Action<string> keys, string command, bool interrupt, Func<TimeSpan, Task> delay, Func<bool>? idle = null, Agent? agent = null)
    {
        if (interrupt)
        {
            keys(agent?.Interrupt ?? TerminalKeys.Escape);
            for (var waited = TimeSpan.Zero; waited < InterruptSettle; waited += InterruptPoll)
            {
                await delay(InterruptPoll);
                if (idle?.Invoke() == true) break;
            }
        }
        keys((agent?.EmptyInput ?? EmptyInput) + command + agent?.CommandSuffix);
        await delay(EnterDelay);
        keys(agent?.Submit ?? TerminalKeys.Enter);
    }
}

/// <summary>A context command waiting for its tab to become idle (#398): sent once then, dropped when the tab's CLI changes or ends.</summary>
/// <param name="TrackId">The tab's track when it was queued; another one (a restart) drops it.</param>
/// <param name="CliStartAt">The CLI's cli-start when it was queued; another one (an in-place restart) drops it.</param>
public sealed record PendingContextCommand(string Kind, string? TrackId, long? CliStartAt);
