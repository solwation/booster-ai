namespace BoosterAI;

/// <summary>Whether a tab's agent can take a command from the usage detail view now (#353), and if not, why.</summary>
public enum CommandAvailability
{
    /// <summary>Idle claude under bs_pty with input requests: the text is typed within a few seconds.</summary>
    Ready,
    /// <summary>A turn runs (or background work, or the tab's processes work): the text can wait for the next idle.</summary>
    Busy,
    /// <summary>A permission prompt waits for the user (#295): nothing is typed until it is answered and the turn ends.</summary>
    Approval,
    /// <summary>A key was pressed in the tab since the turn before this idle began: a draft may be in the prompt.</summary>
    Typed,
    /// <summary>The tab or its CLI is still starting.</summary>
    Starting,
    /// <summary>A restart is requested or under way.</summary>
    Restarting,
    /// <summary>A running claude that does not take input requests (started before #353 without auto-clear or orchestra): restart it.</summary>
    NeedsRestart,
    /// <summary>The CLI exited, the tab closed, was lost or never started.</summary>
    Exited,
    NotStarted,
    /// <summary>Run once (#255): the start command runs and exits.</summary>
    RunOnce,
    Shell,
    /// <summary>codex, agy, aider ...: without hooks nothing says when it is idle or that a permission prompt waits.</summary>
    Unsupported,
}

/// <summary>
/// Commands and prompts typed into a tab's agent from the usage detail view (#353), through the same channel as auto-clear and the
/// orchestra reload: tab-lib.sh's bs_pty and a protocol-2 input request (TabSession.TryRequestInput, kind "command"). Only claude,
/// whose hooks report busy, idle and permission prompts. The text is typed only while claude is idle (its Stop hook, or a session
/// that has run no turn yet), no permission prompt waits, the terminal has been quiet for two seconds and no key was pressed in the
/// tab since the turn before this idle period began; bs_pty checks the same again before the text and before Enter. A turn that runs
/// is never typed into: claude can show a permission prompt seconds before its hook reports it, so "send anyway" cannot be made safe.
/// Line breaks are typed as LF, which claude's prompt takes as a new line (Ctrl+J), and the final Enter (CR) bs_pty sends on its own.
/// </summary>
public static class AgentCommand
{
    public const string Kind = "command";
    public const int MaxLength = 4000;

    /// <summary>How long a written request may wait for its receipt before it is withdrawn (bs_pty polls every second, drops after 10 s).</summary>
    public static readonly TimeSpan ReceiptTimeout = TimeSpan.FromSeconds(15);

    public static bool Supports(string llm) => llm == "claude";

    /// <summary>A tab whose agent may take commands now or later (the box is enabled); the rest explain why not.</summary>
    public static bool Accepts(CommandAvailability a) => a is CommandAvailability.Ready or CommandAvailability.Busy
        or CommandAvailability.Approval or CommandAvailability.Typed;

    public static CommandAvailability Check(TabConfig? launched, TabState? state, Activity activity, bool pendingRestart, bool restarting,
        bool closing, TabLog? log)
    {
        if (launched is null || state is null or TabState.NotStarted) return CommandAvailability.NotStarted;
        if (launched.Llm == Catalog.ShellOnly) return CommandAvailability.Shell;
        if (StartCommands.RunsOnce(launched)) return CommandAvailability.RunOnce;
        if (!Supports(launched.Llm)) return CommandAvailability.Unsupported;
        if (restarting || pendingRestart) return CommandAvailability.Restarting;
        if (state == TabState.Starting) return CommandAvailability.Starting;
        if (state != TabState.Running || closing) return CommandAvailability.Exited;
        if (log is null || !log.CliStarted) return CommandAvailability.Starting;
        if (log.CliExit is not null || log.Exited) return CommandAvailability.Exited;
        if (log is not { InputReady: true, InputProtocol: >= 2, InputReadyAt: not null }) return CommandAvailability.NeedsRestart;
        if (log.ApprovalAt is not null) return CommandAvailability.Approval;
        if (activity != Activity.Idle || log.Activity != Activity.Idle) return CommandAvailability.Busy;
        if (log.InputTypedAt > Since(log)) return CommandAvailability.Typed;
        return CommandAvailability.Ready;
    }

    /// <summary>
    /// Keys after this (epoch-ms, the tab's clock) skip the command: the turn before the current idle began, or for a session that has
    /// run no turn yet, when bs_pty became ready. The same rule as auto-clear and the orchestra reload.
    /// </summary>
    public static long Since(TabLog log) => log.IdleAt is { } idle
        ? log.BusyAt is { } busy && busy <= idle ? busy : idle
        : log.InputReadyAt ?? 0;

    /// <summary>
    /// Whether to write the request now: <see cref="CommandAvailability.Ready"/> and two quiet seconds of terminal output after the idle
    /// began (claude redraws after its Stop hook). Unknown output: never (fail-safe, as auto-clear).
    /// </summary>
    public static bool Due(CommandAvailability availability, TabLog? log, DateTime? lastOutputUtc, DateTime nowUtc)
    {
        if (availability != CommandAvailability.Ready || log is null || lastOutputUtc is not { } output) return false;
        var since = DateTimeOffset.FromUnixTimeMilliseconds(log.IdleAt ?? log.InputReadyAt ?? 0).UtcDateTime;
        return nowUtc - (output > since ? output : since) >= OrchestraReload.QuietTime;
    }

    /// <summary>
    /// What is typed: the text with its line breaks as LF (a new line in claude's prompt) and every other control character
    /// (Escape, Ctrl+C ...) removed so the text can never act as keys, trailing blanks trimmed, then the final CR; null when empty.
    /// </summary>
    public static string? Prepare(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
        var kept = new string([.. normalized.Where(c => c == '\n' || !char.IsControl(c))]).TrimEnd();
        kept = kept.TrimStart('\n');
        if (kept.Length == 0) return null;
        if (kept.Length > MaxLength) kept = kept[..MaxLength];
        return kept + "\r";
    }
}

/// <summary>Where a tab's command (#353) stands: nothing, waiting for idle, written and waiting for the receipt, or its outcome.</summary>
public enum CommandPhase { None, Queued, Sending, Sent, Skipped, NoReceipt, Cancelled }

/// <summary>
/// One tab's command from the usage detail view (#353), kept in memory only: the text is never logged or saved, and a request that
/// no bs_pty picks up is withdrawn (<see cref="AgentCommand.ReceiptTimeout"/>). The status poll advances it
/// (MainViewModel.AdvanceCommand), so a queued command is sent at the next idle also while the view is closed.
/// </summary>
public sealed class AgentCommandState : Observable
{
    private CommandPhase _phase;

    public CommandPhase Phase
    {
        get => _phase;
        // Always raised: a second outcome of the same kind (skipped twice) is news for the receipt too.
        private set { _phase = value; Raise(); }
    }

    /// <summary>The prepared text while it is queued or being sent; returned to the box when it was not typed.</summary>
    internal string? Text { get; private set; }
    /// <summary>Why bs_pty skipped it ("typed", "stale", "invalid") for <see cref="CommandPhase.Skipped"/>.</summary>
    public string? Reason { get; private set; }
    /// <summary>A withdrawn request (no receipt): it was still on disk, so nothing was typed.</summary>
    public bool Withdrawn { get; private set; }
    /// <summary>When the outcome came (local time), for the receipt.</summary>
    public DateTime? At { get; private set; }

    /// <summary>The receipt this request waits for differs from the tab's last one (a step of the tab's clock may move it either way).</summary>
    internal long? Baseline { get; private set; }
    internal long WrittenTicks { get; private set; }

    public bool IsWaiting => Phase is CommandPhase.Queued or CommandPhase.Sending;

    internal void Queue(string prepared)
    {
        Text = prepared;
        Reason = null;
        Withdrawn = false;
        At = null;
        Phase = CommandPhase.Queued;
        Raise(nameof(IsWaiting));
    }

    /// <summary>The track the request was written for; a restart meanwhile does not move it.</summary>
    internal string? TrackId { get; private set; }

    internal void Written(string trackId, long? baseline, long ticks)
    {
        TrackId = trackId;
        Baseline = baseline;
        WrittenTicks = ticks;
        Phase = CommandPhase.Sending;
    }

    internal void Finish(CommandPhase outcome, DateTime at, string? reason = null, bool withdrawn = false)
    {
        Reason = reason;
        Withdrawn = withdrawn;
        At = at;
        // A typed text is gone from memory; one that was not typed goes back to the box (UsageDetailViewModel takes it).
        if (outcome == CommandPhase.Sent) Text = null;
        Phase = outcome;
        Raise(nameof(IsWaiting));
    }

    /// <summary>The view took the text back into its box.</summary>
    internal string? TakeText()
    {
        var text = Text;
        Text = null;
        return text;
    }
}

public sealed partial class MainViewModel
{
    /// <summary>Monotonic milliseconds for a command's receipt timeout; tests replace it.</summary>
    internal Func<long> CommandTicks { get; set; } = () => Environment.TickCount64;

    /// <summary>The command box's availability for <paramref name="row"/> from its latest poll (#353).</summary>
    internal CommandAvailability CommandAvailabilityOf(TabViewModel row) =>
        AgentCommand.Check(row.LaunchedAs, row.State, row.Activity, row.PendingRestart, row.Restarting, IsClosingAll || row.IsClosing, row.InputLog);

    /// <summary>
    /// Queues <paramref name="text"/> for <paramref name="row"/>'s agent and sends it at once when the agent is idle and the terminal
    /// quiet; otherwise the status poll sends it at the next idle (<see cref="AdvanceCommand"/>). False: nothing to send, the tab does
    /// not take commands, or a command already waits.
    /// </summary>
    internal bool SendCommand(TabViewModel row, string? text)
    {
        if (AgentCommand.Prepare(text) is not { } prepared || row.CommandToAgent.IsWaiting || !AgentCommand.Accepts(CommandAvailabilityOf(row))) return false;
        row.CommandToAgent.Queue(prepared);
        if (row.Session is { } session && row.TrackId is { } id)
        {
            try { AdvanceCommand(row, id, session.ReadLog(id), session.LastOutput(id)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return true;
    }

    /// <summary>Takes a queued command back (the view's Avbryt); one already written to the tab is left to its receipt.</summary>
    internal void CancelCommand(TabViewModel row)
    {
        if (row.CommandToAgent.Phase == CommandPhase.Queued) row.CommandToAgent.Finish(CommandPhase.Cancelled, DateTime.Now);
    }

    /// <summary>
    /// A poll's step for the tab's command (#353): a written request gets its receipt (input-sent / input-skipped kind=command) or,
    /// after <see cref="AgentCommand.ReceiptTimeout"/>, is withdrawn so its text does not stay on disk; a queued one is written when
    /// <see cref="AgentCommand.Due"/>, and cancelled when the tab can no longer take it (exited, restarted, closed).
    /// </summary>
    internal void AdvanceCommand(TabViewModel row, string id, TabLog? log, DateTime? lastOutput)
    {
        var command = row.CommandToAgent;
        if (row.Session is not { } session) return;
        if (command.Phase == CommandPhase.Sending)
        {
            if (command.TrackId == id && log is { InputAt: { } at, InputKind: AgentCommand.Kind } && at != command.Baseline)
                command.Finish(log.InputSent ? CommandPhase.Sent : CommandPhase.Skipped, DateTime.Now, log.InputSent ? null : log.InputReason ?? "stale");
            else if (CommandTicks() - command.WrittenTicks > AgentCommand.ReceiptTimeout.TotalMilliseconds)
                command.Finish(CommandPhase.NoReceipt, DateTime.Now, withdrawn: Withdraw(session, command.TrackId ?? id));
            return;
        }
        if (command.Phase != CommandPhase.Queued) return;
        var availability = AgentCommand.Check(row.LaunchedAs, row.State, row.Activity, row.PendingRestart, row.Restarting,
            IsClosingAll || row.IsClosing, log);
        if (!AgentCommand.Accepts(availability))
        {
            command.Finish(CommandPhase.Cancelled, DateTime.Now, "gone");
            return;
        }
        if (!AgentCommand.Due(availability, log, lastOutput, DateTime.UtcNow) || command.Text is not { } text) return;
        try
        {
            // Another request (auto-clear, the orchestra reload) holds the slot: the next poll tries again.
            if (session.TryRequestInput(id, AgentCommand.Since(log!), text, log!, AgentCommand.Kind)) command.Written(id, log!.InputAt, CommandTicks());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool Withdraw(TabSession session, string id)
    {
        try { return session.WithdrawInput(id, AgentCommand.Kind); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
