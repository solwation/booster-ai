namespace BoosterAI;

/// <summary>
/// The terminal view's Rensa and Sammanfatta buttons (#390): they type /clear or /compact plus Enter into the tab through the
/// same path as auto-clear (bs_pty, TabSession.TryRequestInput), so they are only enabled when that is safe: the agent is claude
/// (<see cref="AutoClear.Supports"/>), its CLI runs under bs_pty, and it is idle (no turn, no permission prompt).
/// </summary>
public static class ContextCommand
{
    public const string Clear = AutoClear.Command;
    public const string Compact = "/compact\r";

    /// <summary>Why a command cannot be sent now; <see cref="None"/> when it can.</summary>
    public enum Block { None, Unsupported, Exited, NoPty, Busy }

    public static Block Check(TabConfig? launched, TabState state, Activity activity, bool pendingRestart, bool closing, TabLog? log)
    {
        if (launched is null || !AutoClear.Supports(launched.Llm) || StartCommands.RunsOnce(launched)) return Block.Unsupported;
        if (state != TabState.Running || log is { CliExit: not null } or { Exited: true }) return Block.Exited;
        if (log is not { InputReady: true, InputProtocol: >= 2 }) return Block.NoPty;
        if (closing || pendingRestart || activity != Activity.Idle || log.Activity != Activity.Idle || log.ApprovalAt is not null) return Block.Busy;
        return Block.None;
    }

    /// <summary>The tooltip key for a disabled button.</summary>
    public static string BlockKey(Block block) => block switch
    {
        Block.Unsupported => "terminal.ctx.unsupported",
        Block.Exited => "terminal.ctx.exited",
        Block.NoPty => "terminal.ctx.nopty",
        Block.Busy => "terminal.ctx.busy",
        _ => "",
    };
}
