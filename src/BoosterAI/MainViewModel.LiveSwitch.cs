namespace BoosterAI;

/// <summary>The result of a live switch: whether anything was typed and how many of its steps the CLI confirmed.</summary>
internal readonly record struct LiveSwitchResult(bool Sent, int Confirmed);

/// <summary>
/// The live Modell and effort switch (#615): types <see cref="LiveModelSwitch.Step"/> commands into an idle tab through the same
/// mirror channel and guards as Rensa and Sammanfatta (<see cref="SendContextCommand"/>), and waits for each confirmation.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The tab's output since the switch began, read piece by piece (<see cref="LiveModelSwitch.Follow"/>); tests replace it.</summary>
    internal Func<TabViewModel, Func<string>?> SwitchOutput { get; set; } = row =>
        row.Session is { } session && row.TrackId is { } id ? LiveModelSwitch.Follow(session, id) : null;

    /// <summary>
    /// Types <paramref name="steps"/> one by one into <paramref name="row"/>'s CLI, each after the previous one was confirmed. Nothing is
    /// typed unless the tab is idle as its row shows it (no turn, no permission prompt or open question, no restart waiting), its CLI takes typed
    /// commands (not a shell, not a run-once tab) and its output can be read. Stops at the first step that is refused, not confirmed
    /// within <see cref="LiveModelSwitch.ConfirmTimeout"/>, or whose CLI ended, restarted, opened a question or began closing meanwhile.
    /// </summary>
    internal async Task<LiveSwitchResult> SwitchModelLiveAsync(TabViewModel row, IReadOnlyList<LiveModelSwitch.Step> steps)
    {
        if (steps.Count == 0 || !LiveModelSwitch.Supports(row.LaunchedAs?.Llm) || row.Session is not { } session || row.TrackId is not { } id) return default;
        Action<string>? keys; Func<string>? output; ContextCommand.Agent? agent; long? cliStart;
        using (UiActivity.Enter("live-switch"))
        {
            try
            {
                var log = session.ReadLog(id);
                var live = log is null ? null : UiLiveness(log.Pid);
                if (log is null || live is null || !TabSession.IsAlive(log, live)) return default;
                var state = TabStatus.Evaluate(log, DateTime.UtcNow - row.LaunchedAt, live);
                if (ContextCommand.Check(row.LaunchedAs, state, IsClosingAll || row.IsClosing || row.Restarting, log) != ContextCommand.Block.None) return default;
                if (!row.ContextIdle || log.ApprovalAt is not null || HasOpenQuestion(row, session, id)) return default;
                agent = ContextCommand.AgentOf(row.LaunchedAs?.Llm, log.InterpreterGeneration);
                cliStart = log.CliStartAt;
                if (agent is null || (keys = ContextKeys(row)) is null || (output = SwitchOutput(row)) is null) return default;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
        }
        bool Current()
        {
            if (row.Session != session || row.TrackId != id || IsClosingAll || row.IsClosing || row.Restarting || row.PendingRestart) return false;
            try
            {
                return session.ReadLog(id) is { MirrorProtocol: TabMirror.Protocol, CliExit: null, Exited: false, ApprovalAt: null } current
                    && current.CliStartAt == cliStart
                    && !HasOpenQuestion(row, session, id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        var confirmed = 0;
        foreach (var step in steps)
        {
            if (!Current()) break;
            output();
            await ContextCommand.Type(text => { if (Current()) keys(text); }, step.Command, interrupt: false, ContextDelay, agent: agent);
            var seen = "";
            var outcome = LiveModelSwitch.Outcome.Pending;
            for (var waited = TimeSpan.Zero; waited < LiveModelSwitch.ConfirmTimeout && outcome == LiveModelSwitch.Outcome.Pending && Current();
                 waited += LiveModelSwitch.ConfirmPoll)
            {
                await ContextDelay(LiveModelSwitch.ConfirmPoll);
                seen += output();
                outcome = LiveModelSwitch.Check(step, seen);
            }
            if (outcome != LiveModelSwitch.Outcome.Confirmed) break;
            confirmed++;
        }
        return new(true, confirmed);
    }

    /// <summary>
    /// True while the tab has an unanswered, non-expired channel question — either already shown on the row or freshly written to
    /// its events file before the next poll (including when channel display is off while a running CLI still waits on boosterai_ask).
    /// </summary>
    private static bool HasOpenQuestion(TabViewModel row, TabSession session, string id)
    {
        if (row.HasTerminalQuestions) return true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (row.Channel.Open.Any(q => q.ExpiresAt is null || now < q.ExpiresAt)) return true;
        return session.ReadChannel(id).Open.Count > 0;
    }
}
