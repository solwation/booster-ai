namespace BoosterAI;

/// <summary>
/// The terminal view's Rensa and Sammanfatta buttons (#390, #398, #415): they type /clear or /compact into a claude or agy tab
/// through its mirror channel (tabN.term, the way the view's own keys go), so they work on every claude and agy tab the view can show.
/// They are disabled only when the command cannot be typed at all (<see cref="Check"/>): the agent is unsupported (<see cref="Supports"/>),
/// its CLI has exited, the tab is closing, or it has no mirror. Whether the agent is idle (<see cref="IsIdle"/>, the main window row's Ledig)
/// decides what a click does: idle, the command goes at once (Rensa after its confirmation); otherwise a question offers to wait until the
/// tab is idle (<see cref="TabViewModel.PendingContext"/>), to interrupt the turn now (<see cref="Type"/> with Esc first), or to cancel.
/// </summary>
public static class ContextCommand
{
    public const string Clear = "/clear";
    public const string Compact = "/compact";
    public const string ClearKind = "clear", CompactKind = "compact";

    /// <summary>Agents that take /clear and /compact interactively from the terminal view (#415).</summary>
    public static bool Supports(string? llm) => llm is "claude" or "agy";

    /// <summary>The command a kind types (<see cref="ClearKind"/> or <see cref="CompactKind"/>).</summary>
    public static string CommandOf(string kind) => kind == ClearKind ? Clear : Compact;

    /// <summary>Why a command cannot be typed at all; <see cref="None"/> when it can (now or after the question).</summary>
    public enum Block { None, Unsupported, Exited, Closing, NoPty }

    /// <summary>The answer to the question a click on a busy tab asks.</summary>
    public enum Choice { WhenIdle, Now, Cancel }

    public static Block Check(TabConfig? launched, TabState state, bool closing, TabLog? log)
    {
        if (launched is null || !Supports(launched.Llm) || StartCommands.RunsOnce(launched)) return Block.Unsupported;
        if (state != TabState.Running || log is { CliExit: not null } or { Exited: true }) return Block.Exited;
        if (closing) return Block.Closing;
        if (log is not { MirrorProtocol: TabMirror.Protocol }) return Block.NoPty;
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
        _ => "",
    };

    /// <summary>
    /// Ctrl+E then Ctrl+U eight times: claude's input goes to the end of its line and is deleted line by line, so a draft in the prompt
    /// (or the prompt claude puts back after an interrupted turn) is not sent along with the command. Harmless on an empty input.
    /// </summary>
    public static readonly string EmptyInput = "\u0005" + new string('\u0015', 8);
    /// <summary>Enter follows the command after this pause, so the CLI sees a typed command, not a paste (as bs_pty's requests do).</summary>
    public static readonly TimeSpan EnterDelay = TimeSpan.FromMilliseconds(300);
    /// <summary>
    /// After Esc ("Nu"), at most this long for the turn to end before the command is typed. claude logs no Stop hook for an interrupted
    /// turn (checked against a real claude in a pty, #398), so this bound is what usually ends the wait; a log that does turn idle ends it sooner.
    /// </summary>
    public static readonly TimeSpan InterruptSettle = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan InterruptPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Types <paramref name="command"/> into the CLI through <paramref name="keys"/>: with <paramref name="interrupt"/> first Esc (claude
    /// ends its turn or rejects its permission prompt) and a pause until <paramref name="idle"/> or <see cref="InterruptSettle"/>; then
    /// <see cref="EmptyInput"/> and the command, and Enter after <see cref="EnterDelay"/>.
    /// </summary>
    public static async Task Type(Action<string> keys, string command, bool interrupt, Func<TimeSpan, Task> delay, Func<bool>? idle = null)
    {
        if (interrupt)
        {
            keys(TerminalKeys.Escape);
            for (var waited = TimeSpan.Zero; waited < InterruptSettle; waited += InterruptPoll)
            {
                await delay(InterruptPoll);
                if (idle?.Invoke() == true) break;
            }
        }
        keys(EmptyInput + command);
        await delay(EnterDelay);
        keys(TerminalKeys.Enter);
    }
}

/// <summary>A context command waiting for its tab to become idle (#398): sent once then, dropped when the tab's CLI changes or ends.</summary>
/// <param name="TrackId">The tab's track when it was queued; another one (a restart) drops it.</param>
/// <param name="CliStartAt">The CLI's cli-start when it was queued; another one (an in-place restart) drops it.</param>
public sealed record PendingContextCommand(string Kind, string? TrackId, long? CliStartAt)
{
    public string Command => ContextCommand.CommandOf(Kind);
}
