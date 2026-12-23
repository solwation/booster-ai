using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// "You are typing" (#302): when a tab's bs_pty logs a newer key time (TabLog.InputTypedAt, input-typed, at most once a
/// second), the row says so for <see cref="Window"/> after BoosterAI saw it. The key time comes from the tab's clock (WSL's on
/// Windows, which can differ from Windows' by seconds and step, #278), so only a change of it is compared, never its age: the
/// window starts when a poll first sees the new time, on BoosterAI's own clock. The first reading of a track (a tab just
/// started, or found running after BoosterAI started) only sets the baseline, so an old key never shows as typing.
/// </summary>
public sealed class TypingWatch
{
    /// <summary>
    /// How long the row says "typing" after a poll saw a new key. Longer than the 2-second poll plus the once-a-second log,
    /// so steady typing never flickers between polls; it ends about 4–7 seconds after the last key.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(4);

    private string? _track;
    private bool _primed;
    private long? _typedAt;
    private DateTime? _seenAt;

    /// <summary>A poll's key time for the tab's track (null: no key since the CLI started); true when typing started now.</summary>
    public bool Observe(string? track, long? typedAt, DateTime now)
    {
        if (!_primed || track != _track)
        {
            (_track, _primed, _typedAt, _seenAt) = (track, true, typedAt, null);
            return false;
        }
        var newer = typedAt is { } at && (_typedAt is not { } before || at > before);
        _typedAt = typedAt;
        if (!newer) return false;
        var was = IsTyping(now);
        _seenAt = now;
        return !was;
    }

    public bool IsTyping(DateTime now) => _seenAt is { } seen && now - seen < Window && now >= seen;

    /// <summary>How long typing still shows (null: it does not).</summary>
    public TimeSpan? Remaining(DateTime now) => IsTyping(now) ? _seenAt!.Value + Window - now : null;
}

/// <summary>
/// The active tab (#302): the tab whose terminal has the keyboard focus, from the terminal's focus reports that bs_pty logs
/// (TabLog.FocusInAt). Its row gets a calm accent background and outline, and its name's tooltip says so.
/// </summary>
public static class ActiveTab
{
    /// <summary>
    /// How much later than the focused tab's focus-in another tab's focus-out may come and still be part of the same switch:
    /// two tabs' bs_pty processes read their reports independently, so a switch between tabs can log the old tab's focus-out
    /// a few milliseconds after the new tab's focus-in.
    /// </summary>
    public const long SwitchGraceMs = 1000;

    /// <summary>
    /// The focused row among the polled ones: a running tab whose latest focus report was a focus-in. When several say so (a
    /// tab that missed its focus-out), the latest focus-in wins. When a running tab's focus-out came clearly after that
    /// focus-in, the terminal window itself lost the focus (to BoosterAI, another program), and no row is active. All the
    /// times come from the same tab-side clock.
    /// </summary>
    public static T? Pick<T>(IEnumerable<(T Row, TabState State, TabLog? Log)> polled) where T : class
    {
        return Pick(polled.Where(p => p.State == TabState.Running && p.Log is not null).Select(p => (p.Row, p.Log!.FocusInAt, p.Log.FocusOutAt)));
    }

    /// <summary>The same pick from the running tabs' latest focus-in and focus-out times (the poll's, or the watcher's fast path, #320).</summary>
    public static T? Pick<T>(IEnumerable<(T Row, long? FocusIn, long? FocusOut)> running) where T : class
    {
        var list = running.ToList();
        T? candidate = null;
        long focusIn = 0;
        foreach (var (row, at, _) in list)
            if (at is { } t && (candidate is null || t > focusIn)) (candidate, focusIn) = (row, t);
        if (candidate is null) return null;
        var lastOut = list.Where(p => !ReferenceEquals(p.Row, candidate)).Max(p => p.FocusOut);
        return lastOut > focusIn + SwitchGraceMs ? null : candidate;
    }
}

public sealed partial class TabViewModel
{
    private bool _focused;

    /// <summary>The latest focus-in / focus-out times read for this row (poll or watcher, #320); the fast path updates them from a log tail.</summary>
    internal long? FocusInAt { get; set; }
    internal long? FocusOutAt { get; set; }

    internal bool IsRunningState => _state is TabState.Running;
    private readonly TypingWatch _typing = new();

    /// <summary>The row's tab has the terminal's keyboard focus (#302); only while its CLI runs.</summary>
    public bool IsActiveTab => _focused && _state is TabState.Running && _closeProgress is null;

    /// <summary>A key was typed in the tab in the last seconds (<see cref="TypingWatch"/>); only while its CLI runs.</summary>
    public bool IsTyping => _state is TabState.Running && _closeProgress is null && _typing.IsTyping(_owner.FocusClock());

    public string TypingText => Loc.Get("tab.typing");
    public string TypingTip => Loc.Get("tab.typing.tip");

    /// <summary>The name's tooltip: the folder, and on the active tab a line that says so.</summary>
    public string NameTip => IsActiveTab ? Directory + "\n" + Loc.Get("tab.active.tip") : Directory;

    /// <summary>
    /// The project name's own tooltip: none while the row's hover preview shows the tab (#429), which has the folder in its header,
    /// so the name, the largest part of the cell a click opens the tab from, shows the preview too.
    /// </summary>
    public string? RowNameTip => OpensTerminal ? null : NameTip;

    internal void RaisePreview()
    {
        Raise(nameof(OpensTerminal));
        Raise(nameof(RowNameTip));
    }

    internal void SetFocused(bool focused)
    {
        if (_focused == focused) return;
        _focused = focused;
        RaiseFocus();
    }

    /// <summary>Takes a poll's key time; true when the typing indicator turned on.</summary>
    internal bool ObserveTyping(long? typedAt)
    {
        var started = _typing.Observe(TrackId, typedAt, _owner.FocusClock());
        if (started) RaiseFocus();
        return started;
    }

    internal TimeSpan? TypingRemaining => IsTyping ? _typing.Remaining(_owner.FocusClock()) : null;

    internal void RaiseFocus()
    {
        Raise(nameof(IsActiveTab));
        Raise(nameof(IsTyping));
        Raise(nameof(NameTip));
        Raise(nameof(RowNameTip));
    }
}

public sealed partial class MainViewModel
{
    /// <summary>The clock of the typing indicator (#302); tests replace it.</summary>
    internal Func<DateTime> FocusClock { get; set; } = () => DateTime.UtcNow;
    private DispatcherTimer? _typingTimer;

    /// <summary>
    /// A poll's focus and key readings (#302): marks the active tab, clears it on every other row, and starts the typing
    /// indicator where a new key was seen. Rows that were not polled (not running, or not watched) are never active.
    /// </summary>
    internal void UpdateFocus(IReadOnlyList<(TabViewModel Row, TabState State, TabLog? Log)> polled, bool newerFastReading = false)
    {
        foreach (var tab in Tabs) tab.FocusInAt = tab.FocusOutAt = null;
        foreach (var (row, state, log) in polled)
            if (state == TabState.Running && log is not null) (row.FocusInAt, row.FocusOutAt) = (log.FocusInAt, log.FocusOutAt);
        // A change the log watcher applied while this poll ran is newer than the poll's reading: its mark stays until the next poll.
        if (!newerFastReading) ApplyActiveTab();
        // The key time itself, whatever the state: IsTyping only shows on a running tab, and a reading skipped while the tab
        // was briefly not running would make its old key look new afterwards.
        foreach (var (row, _, log) in polled) row.ObserveTyping(log?.InputTypedAt);
        RefreshTyping();
    }

    /// <summary>Marks the row picked from the rows' focus times; every other row is cleared.</summary>
    private void ApplyActiveTab()
    {
        var active = ActiveTab.Pick(Tabs.Where(t => t.IsRunningState).Select(t => (t, t.FocusInAt, t.FocusOutAt)));
        foreach (var tab in Tabs) tab.SetFocused(tab == active);
    }

    private int _focusRevision;
    internal int FocusRevision => Volatile.Read(ref _focusRevision);

    /// <summary>
    /// The fast path (#320): a tab's log changed, so its tail (the last 16 KB, nothing else is read) is applied to that row's
    /// focus times and the active row is picked again, without waiting for the 2-second poll. Safe on any thread: the reading
    /// is posted to the UI thread (run directly when there is none, as in tests).
    /// </summary>
    internal void OnTabLogChanged(TabSession session, string id)
    {
        string tail;
        try { tail = TabChannel.ReadTail(Path.Combine(session.Directory, id + ".log"), 16 * 1024); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (_uiContext is { } ui) ui.Post(_ => ApplyLogTail(session, id, tail), null);
        else ApplyLogTail(session, id, tail);
    }

    internal void ApplyLogTail(TabSession session, string id, string tail)
    {
        var row = Tabs.FirstOrDefault(t => t.Session == session && t.TrackId == id);
        if (row is null) return;
        var log = TabLog.Parse(tail);
        // A tail without any focus line or reset leaves what the poll read; a CLI start, exit or focus-out ends the old focus-in.
        if (log.FocusInAt is { } focusIn) row.FocusInAt = focusIn;
        else if (log.FocusOutAt is not null || log.CliStartAt is not null || log.CliExit is not null || log.Exited) row.FocusInAt = null;
        row.FocusOutAt = log.FocusOutAt ?? (log.CliStartAt is not null ? null : row.FocusOutAt);
        Interlocked.Increment(ref _focusRevision);
        ApplyActiveTab();
    }

    private SynchronizationContext? _uiContext;
    private readonly Dictionary<string, TabLogWatcher> _logWatchers = new(StringComparer.Ordinal);

    /// <summary>
    /// Off only in tests of the poll alone: without a UI thread the watcher's readings run on pool threads, concurrently with
    /// the poll's, and a test cannot tell which of the two set a row (#480).
    /// </summary>
    internal bool WatchTabLogs { get; set; } = true;

    /// <summary>Starts watching the logs of every session a row belongs to (once per session directory); called by the poll.</summary>
    internal void EnsureLogWatchers(IEnumerable<TabSession> sessions)
    {
        if (!WatchTabLogs) return;
        _uiContext ??= SynchronizationContext.Current;
        foreach (var session in sessions)
        {
            if (_logWatchers.ContainsKey(session.Directory)) continue;
            var watcher = TabLogWatcher.TryStart(session.Directory, TabLogWatcher.Debounce, id => OnTabLogChanged(session, id));
            if (watcher is not null) _logWatchers[session.Directory] = watcher;
        }
    }

    /// <summary>Stops polling and log watchers when the window closes.</summary>
    public void Dispose()
    {
        CancelVoicePreparationForDisposal();
        MaintenanceRestart.Dispose();
        SystemUpdate.Dispose();
        // Flush and cancel their write timers (#496).
        UsageHistory.Dispose();
        LimitAnim.Dispose();
        _disposed = true;
        // AI monitoring (#666): a run under way stops its agent.
        _monitorCancel?.Cancel();
        StopSpeech();
        _poll?.Stop();
        _typingTimer?.Stop();
        foreach (var watcher in _logWatchers.Values) watcher.Dispose();
        _logWatchers.Clear();
    }

    /// <summary>
    /// Ends the typing indicator of rows whose window has passed and schedules the next check: a one-shot UI timer that runs
    /// only while some row shows typing, so the indicator goes away on time even between polls.
    /// </summary>
    internal void RefreshTyping()
    {
        TimeSpan? next = null;
        foreach (var tab in Tabs)
        {
            tab.RaiseFocus();
            if (tab.TypingRemaining is { } left && (next is null || left < next)) next = left;
        }
        _typingTimer?.Stop();
        if (next is null || SynchronizationContext.Current is null) return;
        _typingTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        _typingTimer.Interval = next.Value + TimeSpan.FromMilliseconds(50);
        _typingTimer.Tick -= OnTypingTimer;
        _typingTimer.Tick += OnTypingTimer;
        _typingTimer.Start();
    }

    private void OnTypingTimer(object? sender, EventArgs e)
    {
        _typingTimer?.Stop();
        RefreshTyping();
    }

    /// <summary>
    /// For --screenshot --fake-focus (#302): the first AI tab runs a turn and still holds an older focus-in (a window closed
    /// without its focus-out), the last claude tab got the focus since and its user is typing, read through the real log
    /// parsing and the real focus and typing logic. Nothing starts.
    /// </summary>
    internal void ShowSampleFocus()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ai = Tabs.Where(t => t.Enabled && t.IsAi).ToList();
        if (ai.Count == 0) return;
        var typingTab = ai.LastOrDefault(t => t.Llm == "claude") ?? ai[^1];
        var older = TabLog.Parse($"{now - 90_000} cli-start\n{now - 80_000} focus-in\n{now - 70_000} busy\n");
        string Typing(bool typed) => $"{now - 60_000} cli-start\n{now - 50_000} idle\n{now - 20_000} focus-in\n"
            + (typed ? $"{now - 500} input-typed\n" : "");
        var polled = new List<(TabViewModel, TabState, TabLog?)>();
        foreach (var tab in ai)
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            var log = tab == ai[0] && tab != typingTab ? older : tab == typingTab ? TabLog.Parse(Typing(false)) : null;
            tab.SetState(TabState.Running, null, activity: log?.Activity ?? Activity.Idle);
            if (log is not null) polled.Add((tab, TabState.Running, log));
        }
        // Two polls: the first sets the baseline, the second sees the new key.
        UpdateFocus(polled);
        UpdateFocus(polled.Select(p => p.Item1 == typingTab ? (p.Item1, p.Item2, (TabLog?)TabLog.Parse(Typing(true))) : p).ToList());
    }
}
