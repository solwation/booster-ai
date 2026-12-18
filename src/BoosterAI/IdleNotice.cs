namespace BoosterAI;

/// <summary>
/// The "{tab} is done" notification of a tab that went from working to idle with nothing left to do (#620). The agent's own
/// <c>done</c> report through the status channel notifies in <see cref="MainViewModel.UpdateChannel"/>; this is the fallback
/// from BoosterAI's own activity detection, so it notifies only when the channel did not report done, after the tab has been
/// idle for <see cref="IdleNoticeDelay"/> (a short pause between tool calls is not done).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>How long a tab must stay idle after working before the fallback notifies.</summary>
    internal static readonly TimeSpan IdleNoticeDelay = TimeSpan.FromSeconds(5);
    /// <summary>A channel done this soon after a fallback notice is the same completion: it does not notify again.</summary>
    internal static readonly TimeSpan IdleNoticeDuplicateWindow = TimeSpan.FromSeconds(30);

    private sealed class IdleNoticeState
    {
        public DateTime LaunchedAt;
        public bool SeenIdle;
        public bool Armed;
        public DateTimeOffset? IdleSince;
        public DateTimeOffset WorkedAt;
        public DateTimeOffset? NoticedAt;
        public DateTimeOffset? SoundedAt;
    }

    private readonly Dictionary<TabViewModel, IdleNoticeState> _idleNotice = [];

    /// <summary>
    /// One poll's reading of a tab: arms when it works, notifies once when it has then been idle for the delay. Waiting for a
    /// question or an approval, a blocked or done report, a closing or restarting tab, a one-shot run and shell-only tabs never notify.
    /// </summary>
    internal void NoticeIdle(TabViewModel row, TabState state, Activity activity, TabChannelState channel, DateTimeOffset now)
    {
        ObserveDoneTarget(row, state, activity, now);
        if (!_idleNotice.TryGetValue(row, out var st) || st.LaunchedAt != row.LaunchedAt)
            _idleNotice[row] = st = new() { LaunchedAt = row.LaunchedAt };
        if (state != TabState.Running || !row.IsAi || IsClosingAll || row.IsClosing || row.Restarting || row.PendingRestart
            || row.LaunchedAs is not { } launched || StartCommands.RunsOnce(launched))
        {
            st.Armed = false; st.IdleSince = null;
            return;
        }
        if (activity is Activity.Busy or Activity.Working)
        {
            // CPU-only work right after launch is the CLI starting: only a reported turn (Busy) arms before the first idle.
            if (activity == Activity.Busy || st.SeenIdle) { if (!st.Armed) st.WorkedAt = now; st.Armed = true; }
            st.IdleSince = null;
            return;
        }
        if (activity != Activity.Idle) { st.IdleSince = null; return; }
        st.SeenIdle = true;
        if (!st.Armed) return;
        var status = _cfg.TabStatusChannel ? channel.Status : null;
        var waiting = row.AwaitingApproval || _cfg.TabStatusChannel && channel.Open.Count > 0 || status is { State: AgentState.Blocked };
        var reportedDone = status is { State: AgentState.Done } done && done.At >= st.WorkedAt.ToUnixTimeMilliseconds();
        if (waiting || reportedDone) { st.Armed = false; st.IdleSince = null; return; }
        st.IdleSince ??= now;
        if (now - st.IdleSince.Value < IdleNoticeDelay) return;
        st.Armed = false;
        st.IdleSince = null;
        // Idle detection fired: AI monitoring (#666) covers it in its next run, whatever the notification settings.
        MonitorEvent();
        if (!_cfg.IdleNotifications || !AllowInfoNotification()) return;
        if (_cfg.Notifications)
        {
            st.NoticedAt = now;
            var text = status is { State: AgentState.Idle } ? status.Text.Trim() : null;
            DoneNotified(row, now, sawIdle: true);
            ShowNotification(Loc.Format("notify.agent.done", row.Name.Trim()), string.IsNullOrEmpty(text) ? Loc.Get("notify.agent.done.idle") : text, true);
        }
        // Marked apart from NoticedAt: with Notifications off only the sound announces the completion (#654).
        st.SoundedAt = now;
        PlaySound(SoundEffect.Finished);
    }

    /// <summary>True when the fallback just announced this tab's completion, so a channel done right after it is the same event.</summary>
    private bool IdleNoticeJustSent(TabViewModel row, DateTimeOffset now) =>
        _idleNotice.TryGetValue(row, out var st) && st.NoticedAt is { } at && now - at < IdleNoticeDuplicateWindow;

    /// <summary>True when the fallback just played the Finished sound for this tab, so a channel done right after it does not play it again.</summary>
    private bool IdleSoundJustPlayed(TabViewModel row, DateTimeOffset now) =>
        _idleNotice.TryGetValue(row, out var st) && st.SoundedAt is { } at && now - at < IdleNoticeDuplicateWindow;
}
