using System.Globalization;

namespace BoosterAI;

/// <summary>
/// AI monitoring (#666): with Settings → AI assistance → AI-övervakning on, the shared assistant (<see cref="IAssistant"/>, #665)
/// gets a trimmed context of the open tabs (<see cref="MonitorContext"/>) when <see cref="MonitorSchedule"/> says a run is due,
/// and answers with a short summary and the tabs that need the user (<see cref="MonitorAnswer"/>). A new summary shows as a notice in
/// the top status strip (<see cref="MonitorToastView"/>, #678), and a button among the top-right ones
/// shows the latest again; a flagged tab gets a marker and, through the usual notification settings, a notification, but not again while the next run flags it the same way.
/// Off means off: no event is recorded, no context is read and the assistant is never asked.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The assistant AI monitoring asks; tests replace it.</summary>
    internal IAssistant MonitorAssistant { get; set; } = AssistantServices.Default;
    /// <summary>The last screen lines of a tab's mirror (read off the UI thread); tests replace it.</summary>
    internal Func<TabSession, string, IReadOnlyList<string>> MonitorScreen { get; set; } = (session, id) =>
    {
        using var mirror = session.Mirror(id);
        return mirror is null ? [] : VoiceContext.ScreenTail(mirror, MonitorContext.ScreenLines);
    };

    private readonly MonitorSchedule _monitorSchedule = new();
    private CancellationTokenSource? _monitorCancel;
    /// <summary>The run under way, or the last one; tests await it.</summary>
    internal Task MonitorRun { get; private set; } = Task.CompletedTask;
    internal MonitorSchedule MonitorScheduleState => _monitorSchedule;

    private string? _monitorSummary;
    // One successful run only. Match a CLI across reordering, never by tab number or display name.
    private readonly Dictionary<(TabSession Session, string Id, long? Start), string> _previousMonitorStates = [];
    private DateTimeOffset? _monitorSummaryAt;
    private DateTimeOffset? _monitorLastRun;
    private string? _monitorError;
    /// <summary>--fake-monitor only (#708): a fixed countdown and an enabled Uppdatera button, as when a tab works.</summary>
    private bool _monitorSampleCountdown;

    /// <summary>The latest summary; null before the first successful run and after switching off.</summary>
    public string? MonitorSummary => _monitorSummary;
    /// <summary>The summary button (top right on the main page and in the terminal view) shows: monitoring is on and there is a summary.</summary>
    public bool HasMonitorSummary => _cfg.AssistantMonitor && _monitorSummary is not null;
    /// <summary>When the summary was made, as the notice shows it ("kl. 14:32").</summary>
    public string MonitorSummaryTime => _monitorSummaryAt is { } at ? Loc.Format("monitor.toast.at", MonitorClockText(at)) : "";
    /// <summary>
    /// The tabs the latest run flagged (#679), in tab order, as the notice lists them under the summary: the kind, the tab's name
    /// (a subtab as Project › Subtab) and the whole reason. Empty without flags or while monitoring is off.
    /// </summary>
    public IReadOnlyList<MonitorFlagRow> MonitorFlagRows => !HasMonitorSummary ? []
        : Tabs.Where(ListsMonitorFlag).Select(t => new MonitorFlagRow(t, t.MonitorFlag!)).ToList();
    public bool HasMonitorFlagRows => HasMonitorSummary && Tabs.Any(ListsMonitorFlag);
    /// <summary>A closing tab has no row (#679): a click would go to a tab on its way out.</summary>
    private static bool ListsMonitorFlag(TabViewModel t) => t.MonitorFlag is not null && !t.IsClosing;

    /// <summary>The notice's list follows the tabs (#679): a flag set or cleared outside a run, a tab removed or closing.</summary>
    internal void MonitorFlagsChanged()
    {
        Raise(nameof(MonitorFlagRows));
        Raise(nameof(HasMonitorFlagRows));
        RaiseStrip();
    }

    /// <summary>The notice's accessible name: its text and when it was made.</summary>
    public string MonitorSummaryName => _monitorSummary is null ? "" : Loc.Format("monitor.toast.name", _monitorSummary, MonitorClockText(_monitorSummaryAt!.Value));
    /// <summary>The summary button's tooltip and accessible name: what a click does now.</summary>
    public string MonitorSummaryButtonTip => Loc.Get(ShowMonitorSummary
        ? (TerminalSummaryMode ? "monitor.toast.collapse" : "monitor.toast.button.hide") : "monitor.toast.button.show");
    public string MonitorCloseTip => Loc.Get(TerminalSummaryMode ? "monitor.toast.collapse" : "monitor.toast.close.tip");
    public string MonitorCloseName => Loc.Get(TerminalSummaryMode ? "monitor.toast.collapse" : "monitor.toast.close");

    // In the terminal, the setting owns the central strip even before the first result (#727).
    // Only the details can close. The main page still has its timed notice.
    private bool _inTerminal;
    private bool _questionCollapsed;
    internal bool TerminalSummaryMode => _inTerminal && AssistantMonitor && AssistantMonitorLine;
    public bool ShowChannelStrip => TerminalSummaryMode ? AnswerReceipts.Count > 0 : !ShowMonitorSummary;
    public bool ShowMonitorStrip => TerminalSummaryMode ? HasMonitorSummary && AnswerReceipts.Count == 0 : ShowMonitorSummary;
    public bool CompactTerminalSummary => TerminalSummaryMode && !MonitorSummaryExpanded;
    // Two conductors may share a repository, so show the individual numbers without adding them.
    internal string OrchestraCounts() => string.Join("    ·    ", Tabs
        .Where(t => !t.IsClosing && !t.Restarting && t.ActiveIssues.HasValue && !t.AgentStatusStale)
        .Select(t => (t.Parent is { } parent ? parent.Name + " › " : "") + t.Name + "  " + t.IssueCountLabel));

    public string MonitorIssueCounts { get; private set; } = "";
    public bool HasMonitorIssueCounts => MonitorIssueCounts.Length > 0;

    private void UpdateMonitorIssueCounts()
    {
        var current = MonitorSummaryExpanded ? OrchestraCounts() : "";
        if (current == MonitorIssueCounts) return;
        MonitorIssueCounts = current;
        Raise(nameof(MonitorIssueCounts));
        Raise(nameof(HasMonitorIssueCounts));
    }

    private bool HasMonitorQuestion => Tabs.Any(t => !t.IsClosing && t.MonitorFlag?.Kind == MonitorFlagKind.Question);

    internal void SetMonitorTerminal(bool visible)
    {
        if (_inTerminal == visible) return;
        _inTerminal = visible;
        _toastHovered = false;
        RaiseStrip();
    }

    internal void RaiseStrip()
    {
        Raise(nameof(ShowChannelStrip));
        Raise(nameof(ShowMonitorStrip));
        Raise(nameof(ShowMonitorSummary));
        Raise(nameof(MonitorSummaryPinned));
        Raise(nameof(MonitorSummaryExpanded));
        Raise(nameof(CompactTerminalSummary));
        UpdateMonitorIssueCounts();
        Raise(nameof(MonitorSummaryButtonTip));
        Raise(nameof(MonitorCloseTip));
        Raise(nameof(MonitorCloseName));
    }

    // The notice (#678): shown by a new summary (with AssistantMonitorLine on) until its time runs out, or pinned by the button until
    // closed. Its countdown waits while the pointer is over it. It never takes focus; MonitorToastTick expires it on the status poll.
    private bool _toastShown;
    private bool _toastPinned;
    private bool _toastHovered;
    private DateTimeOffset _toastUntil;
    private TimeSpan _toastLeft;

    /// <summary>How long a notice that came by itself stays: 6 s plus 45 ms a character, at least 8 s and at most 25 s.</summary>
    internal static TimeSpan MonitorToastDuration(string text) =>
        TimeSpan.FromMilliseconds(Math.Clamp(6000 + 45.0 * text.Length, 8000, 25000));
    /// <summary>What is left of a notice's time when the pointer leaves it, at the least.</summary>
    internal static readonly TimeSpan MonitorToastGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The button controls the timed notice or, in terminal summary mode, its expanded details.
    /// </summary>
    public bool ShowMonitorSummary
    {
        get => HasMonitorSummary && (TerminalSummaryMode
            ? _toastPinned || (!_questionCollapsed && HasMonitorQuestion)
            : _toastShown);
        set
        {
            // Without a summary there is nothing to show (the button is hidden then); the binding reads the false back.
            if (value && !HasMonitorSummary) { Raise(); return; }
            if (TerminalSummaryMode && !value)
            {
                _questionCollapsed = true;
                _toastHovered = false;
            }
            else if (_toastShown == value && _toastPinned == value) return;
            _toastShown = _toastPinned = value;
            RaiseToast();
        }
    }

    /// <summary>The shown notice stays until closed: the button showed it.</summary>
    public bool MonitorSummaryPinned => ShowMonitorSummary && _toastPinned;

    /// <summary>Open the full text over the page for a question, a deliberate request or a hover (#716).</summary>
    public bool MonitorSummaryExpanded => ShowMonitorStrip && (_toastPinned || _toastHovered
        || ((!TerminalSummaryMode || !_questionCollapsed) && HasMonitorQuestion));

    /// <summary>The summary button: shows the latest summary pinned, or hides the notice that shows.</summary>
    internal void ToggleMonitorSummary() => ShowMonitorSummary = !ShowMonitorSummary;

    /// <summary>The notice's ×: hides the shown notice only; no setting changes, and the button shows it again.</summary>
    internal void CloseMonitorSummary() => ShowMonitorSummary = false;

    /// <summary>The pointer is over the notice (or left it): its countdown waits, and resumes with at least <see cref="MonitorToastGrace"/>.</summary>
    internal void MonitorSummaryHover(bool over)
    {
        if (_toastHovered == over || (over && !ShowMonitorStrip)) return;
        _toastHovered = over;
        Raise(nameof(MonitorSummaryExpanded));
        Raise(nameof(CompactTerminalSummary));
        UpdateMonitorIssueCounts();
        var now = Clock();
        if (over) _toastLeft = _toastUntil - now;
        else _toastUntil = now + (_toastLeft > MonitorToastGrace ? _toastLeft : MonitorToastGrace);
    }

    /// <summary>The status poll's tick: a notice that came by itself goes when its time is up, unless the pointer is over it.</summary>
    internal void MonitorToastTick()
    {
        if (!_toastShown || _toastPinned || _toastHovered || Clock() < _toastUntil) return;
        _toastShown = false;
        RaiseToast();
    }

    private void RaiseToast()
    {
        // A hidden notice cannot be under the pointer any more; the next one counts down until the pointer enters it.
        if (!ShowMonitorStrip) _toastHovered = false;
        RaiseStrip();
    }

    /// <summary>Settings → AI assistance: the last run and its error, or what monitoring waits for.</summary>
    public string MonitorStatusText =>
        !_cfg.AssistantMonitor ? Loc.Get("monitor.status.off")
        : _monitorSchedule.Running ? Loc.Get("monitor.status.running")
        : _monitorLastRun is not { } last ? Loc.Format("monitor.status.never", MonitorMinutesText(_cfg.AssistantMonitorMinutes))
        : _monitorError is { } error ? Loc.Format("monitor.status.failed", MonitorClockText(last), Loc.Get("monitor.error." + error))
        : Loc.Format("monitor.status.last", MonitorClockText(last));
    public bool MonitorHasError => _cfg.AssistantMonitor && !_monitorSchedule.Running && _monitorLastRun is not null && _monitorError is not null;

    /// <summary>
    /// Settings → AI assistance: show summaries automatically, persistently in terminals and briefly elsewhere. Off, only the
    /// summary button shows it. Flags and notifications go on regardless.
    /// </summary>
    public bool AssistantMonitorLine
    {
        get => _cfg.AssistantMonitorLine;
        set
        {
            if (_cfg.AssistantMonitorLine == value) return;
            _cfg.AssistantMonitorLine = value;
            Raise();
            if (_inTerminal && !value) _toastShown = _toastPinned = _toastHovered = false;
            RaiseStrip();
        }
    }

    /// <summary>The interval choices while some tab works, in minutes; 10 by default.</summary>
    public IReadOnlyList<MonitorIntervalChoice> MonitorIntervals { get; } =
        AppConfig.MonitorMinuteChoices.Select(m => new MonitorIntervalChoice(m, MonitorMinutesText(m))).ToList();
    public MonitorIntervalChoice? MonitorInterval
    {
        get => MonitorIntervals.FirstOrDefault(c => c.Minutes == _cfg.AssistantMonitorMinutes);
        set
        {
            if (value is null || value.Minutes == _cfg.AssistantMonitorMinutes) return;
            _cfg.AssistantMonitorMinutes = value.Minutes;
            ApplyMonitorInterval();
            Raise(); Raise(nameof(MonitorStatusText));
        }
    }
    private static string MonitorMinutesText(int minutes) => Loc.FormatCount("monitor.minutes", minutes);

    private static string MonitorClockText(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Switched on: a first run soon. Switched off: the run under way stops and the summary and markers go.</summary>
    private void MonitorSwitched()
    {
        ApplyMonitorInterval();
        if (_cfg.AssistantMonitor) _monitorSchedule.Request();
        else StopMonitor();
        RaiseMonitor();
    }

    /// <summary>The schedule follows the saved interval: from the start, and after a change here or in another instance (#674).</summary>
    private void ApplyMonitorInterval() => _monitorSchedule.Interval = TimeSpan.FromMinutes(_cfg.AssistantMonitorMinutes);

    /// <summary>
    /// Monitoring settings another instance saved (#674) take effect as if changed here: switching on or off runs
    /// <see cref="MonitorSwitched"/> (off clears the summary and markers), the interval reaches the schedule and the
    /// interval, line and summary bindings update. <paramref name="wasOn"/> is <see cref="AppConfig.AssistantMonitor"/> before the merge.
    /// </summary>
    private void MonitorSettingsTakenOver(bool wasOn)
    {
        if (_inTerminal && !AssistantMonitorLine && !_toastPinned) _toastShown = false;
        if (_cfg.AssistantMonitor != wasOn) MonitorSwitched();
        else { ApplyMonitorInterval(); RaiseMonitor(); }
        Raise(nameof(MonitorInterval));
        Raise(nameof(AssistantMonitorLine));
    }

    private void StopMonitor()
    {
        StopSpeech();
        _monitorCancel?.Cancel();
        _monitorCancel = null;
        _monitorSchedule.Reset();
        _monitorSummary = null;
        _previousMonitorStates.Clear();
        _monitorSummaryAt = null;
        _monitorError = null;
        _monitorSampleCountdown = false;
        _toastShown = _toastPinned = _toastHovered = false;
        foreach (var tab in Tabs) { tab.SetMonitorFlag(null); tab.ForgetMonitorAnswer(); }
    }

    private void RaiseMonitor()
    {
        RaiseStrip();
        foreach (var name in new[] { nameof(MonitorSummary), nameof(HasMonitorSummary),
            nameof(MonitorSummaryTime), nameof(MonitorSummaryName), nameof(MonitorStatusText), nameof(MonitorHasError), nameof(MonitorFlagRows),
            nameof(HasMonitorFlagRows), nameof(MonitorNextText), nameof(CanRefreshMonitor), nameof(MonitorRunning), nameof(MonitorRefreshTip) }) Raise(name);
    }

    /// <summary>An event the summary should cover (a question, an approval, idle detection, done or blocked); nothing while off.</summary>
    internal void MonitorEvent()
    {
        if (_cfg.AssistantMonitor) _monitorSchedule.Request();
    }

    /// <summary>
    /// A tab flagged as needing your answer got one (#707): Enter in the embedded terminal, a dictated prompt sent to it, or its agent
    /// starting to work again (which covers answers typed in Windows Terminal). The question flag goes at once, from the tab, its tooltip
    /// and the notice's list, and a new run is requested; <see cref="MonitorSchedule.MinGap"/> still applies, so one within the gap starts
    /// when it ends. The tab remembers the answered question, so the next run flagging it again brings the marker back without a second
    /// notification. A problem flag is left to the next run.
    /// </summary>
    internal void MonitorQuestionAnswered(TabViewModel row)
    {
        if (row.MonitorFlag is not { Kind: MonitorFlagKind.Question } || !Tabs.Contains(row)) return;
        // A run under way read the screen before the answer: its question flag for this tab is stale (MonitorFlagAfterAnswer).
        row.RememberMonitorAnswer(_monitorSchedule.Running ? _monitorSchedule.LastStart : null);
        row.SetMonitorFlag(null);
        MonitorEvent();
    }

    /// <summary>
    /// A run's flag for a tab, after any answer to its question (#707): a question flag from the run that was under way when the answer
    /// came is dropped (it describes the screen before the answer), and an answered question counts as still flagged when deciding whether
    /// the flag is new. Notify: a new or changed flag (#666/#679).
    /// </summary>
    internal (MonitorFlag? Flag, bool Notify) MonitorFlagAfterAnswer(TabViewModel row, MonitorFlag? flag)
    {
        if (flag is { Kind: MonitorFlagKind.Question } && AnsweredDuringThisRun(row)) flag = null;
        var before = row.MonitorFlag?.Kind ?? (row.MonitorQuestionAnswered ? MonitorFlagKind.Question : null);
        return (flag, flag is not null && before != flag.Kind);
    }

    /// <summary>After a run's answer: an answer it already saw is forgotten; one given while it ran waits for the next run.</summary>
    private void ForgetMonitorAnswers()
    {
        foreach (var tab in Tabs) if (!AnsweredDuringThisRun(tab)) tab.ForgetMonitorAnswer();
    }

    private bool AnsweredDuringThisRun(TabViewModel row) =>
        row.MonitorQuestionAnswered && row.MonitorAnsweredDuringRun is { } run && run == _monitorSchedule.LastStart;

    /// <summary>The tabs monitoring describes: AI tabs whose CLI runs, or ended with an error, and are not closing.</summary>
    internal IReadOnlyList<TabViewModel> MonitoredTabs() =>
        Tabs.Where(t => t.IsAi && t.Session is not null && t.TrackId is not null && !t.IsClosing && !t.Restarting && (t.IsRunning || t.IsExitError)).ToList();

    /// <summary>Every status poll: starts a run when one is due. Does nothing while monitoring is off.</summary>
    internal void MonitorTick()
    {
        if (!_cfg.AssistantMonitor || _disposed || IsClosingAll) return;
        var tabs = MonitoredTabs();
        var working = AnyMonitorWorking(tabs);
        var now = Clock();
        if (!_monitorSchedule.Due(now, tabs.Count > 0, working)) return;
        StartMonitorRun(tabs, now);
    }

    private static bool AnyMonitorWorking(IReadOnlyList<TabViewModel> tabs) =>
        tabs.Any(t => t.IsRunning && t.Activity is Activity.Busy or Activity.Working);

    /// <summary>
    /// The notice's Uppdatera button (#708): a run now, with the tabs' current context, also within <see cref="MonitorSchedule.MinGap"/>.
    /// Nothing while off, while a run is under way (no double run) or when no tab can be described. Returns whether a run started.
    /// </summary>
    internal bool RefreshMonitor()
    {
        if (!CanRefreshMonitor) return false;
        StartMonitorRun(MonitoredTabs(), Clock());
        return true;
    }

    /// <summary>The Uppdatera button is enabled: monitoring is on, no run is under way and some tab can be described.</summary>
    public bool CanRefreshMonitor => _monitorSampleCountdown || _cfg.AssistantMonitor && !_disposed && !IsClosingAll && !_monitorSchedule.Running && MonitoredTabs().Count > 0;

    /// <summary>A run is under way: the notice's button shows that it works.</summary>
    public bool MonitorRunning => _cfg.AssistantMonitor && _monitorSchedule.Running;

    /// <summary>The Uppdatera button's tooltip and accessible name.</summary>
    public string MonitorRefreshTip => Loc.Get(_monitorSchedule.Running ? "monitor.toast.refresh.running" : "monitor.toast.refresh");

    /// <summary>
    /// The notice's line about the next automatic run (#708), from <see cref="MonitorSchedule.NextDue"/>: a countdown, that nothing is
    /// scheduled, that a requested run waits for the gap, or that one is under way.
    /// </summary>
    public string MonitorNextText
    {
        get
        {
            if (_monitorSampleCountdown) return Loc.Format("monitor.toast.next.in", "4:12");
            if (_monitorSchedule.Running) return Loc.Get("monitor.toast.next.running");
            var tabs = MonitoredTabs();
            var now = Clock();
            if (_monitorSchedule.NextDue(now, tabs.Count > 0, AnyMonitorWorking(tabs)) is not { } at) return Loc.Get("monitor.toast.next.none");
            var left = at - now;
            var seconds = left > TimeSpan.Zero ? (int)Math.Ceiling(left.TotalSeconds) : 0;
            if (seconds == 0 && _monitorSchedule.Pending) return Loc.Get("monitor.toast.next.soon");
            var clock = $"{seconds / 60}:{(seconds % 60).ToString("00", CultureInfo.InvariantCulture)}";
            return Loc.Format(_monitorSchedule.Pending ? "monitor.toast.next.pending" : "monitor.toast.next.in", clock);
        }
    }

    /// <summary>
    /// The countdown's once-a-second tick (#708), driven by the notice only while it shows; the notice that hides stops its timer,
    /// so a hidden notice costs nothing.
    /// </summary>
    internal void MonitorCountdownTick()
    {
        UpdateMonitorIssueCounts();
        Raise(nameof(MonitorNextText));
        Raise(nameof(CanRefreshMonitor));
    }

    private void StartMonitorRun(IReadOnlyList<TabViewModel> tabs, DateTimeOffset now)
    {
        var channelOn = _cfg.TabStatusChannel;
        var previousSummary = _monitorSummary;
        var snapshot = tabs.Select((row, i) =>
        {
            var key = (Session: row.Session!, Id: row.TrackId!, Start: row.CliStartAt);
            var state = MonitorState(row);
            if (row.ActiveIssues is int count && !row.AgentStatusStale)
                state += " (active orchestra issues: " + count.ToString(CultureInfo.InvariantCulture) + ")";
            var approval = row.AwaitingApproval && row.ApprovalMessage is { Length: > 0 } m ? ": " + m : "";
            var tab = new MonitorTab(i + 1, row.Parent is { } parent ? $"{parent.Name.Trim()} › {row.Name.Trim()}" : row.Name.Trim(),
                row.Directory, row.LaunchedAs?.Llm ?? row.Llm, row.LaunchedAs?.Model ?? row.Model, state + approval,
                channelOn ? row.Channel : TabChannelState.Empty, _previousMonitorStates.GetValueOrDefault(key));
            return (Row: row, Key: key, Running: row.IsRunning, State: state, Tab: tab);
        }).ToList();
        var speechLanguage = AssistantReadAloud && SpeechVolume > 0 ? SpeechLanguage.Id : null;
        // Auto speaks the on-screen text with the voice of its own language, so it never asks for a translation (#704).
        var translate = speechLanguage is not (null or AppConfig.AutoSpeechLanguage) && speechLanguage != Loc.Language;
        var instruction = MonitorContext.Instruction(Loc.Language == "sv" ? "Swedish" : "English",
            translate ? (speechLanguage == "sv" ? "Swedish" : "English") : null);
        var cancel = _monitorCancel = new CancellationTokenSource();
        var screen = MonitorScreen;
        var assistant = MonitorAssistant;
        _monitorSchedule.Started(now);
        RaiseMonitor();
        MonitorRun = RunMonitorAsync();

        async Task RunMonitorAsync()
        {
            MonitorAnswer? answer = null;
            string? error = null;
            try
            {
                // Built before the first await, on the UI thread: a removed saved account fails here, before any tab is read (#673).
                var request = AssistantRequestFor(instruction, "-");
                var (input, names) = await Task.Run(() =>
                {
                    var secrets = VoiceContext.KnownSecrets();
                    var labels = snapshot.Take(MonitorContext.MaxTabs).Select(s => VoiceContext.CleanLabel(s.Tab.Name, secrets)).ToList();
                    var context = MonitorContext.Compose(snapshot.Select(s =>
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        IReadOnlyList<string> lines;
                        try { lines = screen(s.Key.Session, s.Key.Id); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lines = []; }
                        return (s.Tab, lines);
                    }).ToList(), secrets, previousSummary: previousSummary);
                    return (context, labels);
                }, cancel.Token);
                var text = await assistant.AskAsync(request with { Input = input }, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                // Only the tabs the context described can be flagged: it holds at most MaxTabs of them (#675).
                answer = MonitorAnswer.Parse(text, names.Count)?.WithProjectNames(names);
                if (answer is null) error = "answer";
            }
            catch (AssistantException e) { error = AssistantService.Codes.Contains(e.Code) ? e.Code : "failed"; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception) { error = "failed"; }
            finally
            {
                if (ReferenceEquals(_monitorCancel, cancel)) { _monitorSchedule.Finished(); _monitorCancel = null; }
                cancel.Dispose();
            }
            if (!_cfg.AssistantMonitor || _disposed) return;
            _monitorLastRun = Clock();
            _monitorError = error;
            if (answer is not null)
            {
                _previousMonitorStates.Clear();
                foreach (var s in snapshot.Take(MonitorContext.MaxTabs))
                    _previousMonitorStates[s.Key] = s.State;
                // A tab whose session, track or CLI changed during the run (restarted, ended, closing) is not the one described (#675):
                // it gets no flag or notification, and a flag left from an earlier run goes.
                var monitored = MonitoredTabs();
                ApplyMonitorAnswer(answer, snapshot.Select(s => ReferenceEquals(s.Row.Session, s.Key.Session) && s.Row.TrackId == s.Key.Id
                    && s.Row.CliStartAt == s.Key.Start && s.Row.IsRunning == s.Running && monitored.Contains(s.Row) ? s.Row : null).ToList(), speechLanguage);
            }
            RaiseMonitor();
        }
    }

    /// <summary>What BoosterAI knows of a tab's state, in the assistant's language (English).</summary>
    private static string MonitorState(TabViewModel row) =>
        row.AwaitingApproval ? "waiting for the user's approval in the terminal"
        : row.IsExitError ? "the agent's CLI ended with an error"
        : row.Activity switch
        {
            Activity.Busy or Activity.Working => "working",
            Activity.Idle => "idle, waiting for input",
            Activity.Watching => "turn done, background work still running",
            _ => "running",
        };

    /// <summary>
    /// Shows a run's answer: the summary, as a notice when Settings → AI assistance lets new summaries show by themselves (a pinned
    /// notice stays pinned and shows the new text), and a marker on each flagged tab of the run. A tab flagged as in the previous run (the same
    /// kind) keeps its marker without a new notification; a new or changed flag notifies once, through the usual settings.
    /// A null row is a tab of the run that is no longer the one described (#675): it is skipped, and so loses any marker.
    /// </summary>
    internal void ApplyMonitorAnswer(MonitorAnswer answer, IReadOnlyList<TabViewModel?> rows, string? speechLanguage = null)
    {
        // A language switch during the request invalidates its audio. Reopening the notice never replays it.
        bool translate = speechLanguage != AppConfig.AutoSpeechLanguage && speechLanguage != Loc.Language;
        List<string?>? messages = AssistantReadAloud && speechLanguage == SpeechLanguage.Id
            ? [translate ? answer.SpokenSummary : answer.Summary] : null;
        _questionCollapsed = false;
        _monitorSummary = answer.Summary;
        _monitorSummaryAt = Clock();
        if (!_toastPinned && _cfg.AssistantMonitorLine)
        {
            _toastShown = true;
            var duration = MonitorToastDuration(answer.Summary);
            _toastUntil = _monitorSummaryAt.Value + duration;
            _toastLeft = duration;
        }
        foreach (var tab in Tabs.Where(t => !rows.Contains(t))) tab.SetMonitorFlag(null);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null || !Tabs.Contains(row)) continue;
            var flag = answer.Flags.FirstOrDefault(f => f.Tab == i + 1);
            (flag, var notify) = MonitorFlagAfterAnswer(row, flag);
            row.SetMonitorFlag(flag);
            if (!notify || flag is null) continue;
            messages?.Add(translate ? flag.SpokenReason : flag.Reason);
            if (_cfg.Notifications && AllowInfoNotification())
                ShowNotification(MonitorNotificationTitle(row, flag), MonitorNotificationBody(flag), false);
        }
        ForgetMonitorAnswers();
        if (messages is not null) ReadMessages(messages, speechLanguage!, notice: true);
    }

    /// <summary>A flag's desktop notification (#666): the tab and what it needs in the title, kept short so the name shows whole.</summary>
    internal static string MonitorNotificationTitle(TabViewModel row, MonitorFlag flag) =>
        Loc.Format(flag.Kind == MonitorFlagKind.Question ? "monitor.notify.question" : "monitor.notify.problem", row.Name.Trim());
    /// <summary>Its body leads with the source (#679), so it never reads as the agent's own done or blocked notification.</summary>
    internal static string MonitorNotificationBody(MonitorFlag flag) => Loc.Format("monitor.notify.body", flag.Reason);

    /// <summary>
    /// For --screenshot --fake-monitor [long|compact]: an invented summary (about 380 characters with long, to show the notice wraps it whole)
    /// and the second and third AI sample tabs flagged (a question and a problem); nothing runs, no notification.
    /// </summary>
    internal void ShowSampleMonitor(bool longText = false, bool compact = false)
    {
        ShowNotification = (_, _, _) => { };
        _cfg.AssistantMonitor = true;
        _cfg.AssistantMonitorLine = true;
        var sv = Loc.Language == "sv";
        var rows = Tabs.Where(t => t.Enabled && t.IsAi).ToList();
        var flags = new[]
        {
            new MonitorFlag(2, MonitorFlagKind.Question, sv ? "Väntar på besked om vilken gren rättelsen ska till." : "Waiting to hear which branch the fix goes into."),
            new MonitorFlag(3, MonitorFlagKind.Problem, sv ? "Samma inloggningstest har fallit tre gånger i rad med ett tidsfel."
                : "The same sign-in test has failed three times in a row with a timeout."),
        }.Where(f => f.Tab <= rows.Count).ToList();
        _monitorLastRun = Clock();
        _monitorSampleCountdown = true;
        var summary = (sv, longText) switch
        {
            (true, false) => "Versionsanteckningarna är klara. Inloggningstestet har nu nått tidsgränsen för tredje gången.",
            (false, false) => "The release notes are ready. The sign-in test has now timed out for the third time.",
            (true, true) => "Sedan sist har de två första stegen i integrationstesterna gått igenom. I det tredje steget har inloggningstestet "
                + "nu nått tidsgränsen tre gånger i rad. De andra testerna i samma steg är klara och har gått igenom. "
                + "Rättelsen för datumformatet är också klar. Välj vilken gren den ska till så att agenten kan köra återstående tester med rättelsen på plats.",
            _ => "The first two stages of the integration tests have passed since the last update. In the third stage, the sign-in test "
                + "has now timed out three times in a row. All the other tests in that stage have finished and passed. "
                + "The date format fix is also ready. Choose which branch should get the fix so the agent can run the remaining tests with it in place.",
        };
        if (compact)
        {
            flags.Clear();
            summary = sv ? "Atlas är klar med testerna. Boreal bygger nu installationspaketet."
                : "Atlas has finished testing. Boreal is now building the installer.";
        }
        ApplyMonitorAnswer(new(summary, flags), rows);
        Raise(nameof(AssistantMonitor));
        RaiseMonitor();
    }
}

/// <summary>A tab in the notice's list of flagged tabs (#679): what a row shows and reads out; a click goes to <see cref="Tab"/>.</summary>
public sealed record MonitorFlagRow(TabViewModel Tab, bool IsProblem, string KindText, string TabName, string Reason)
{
    internal MonitorFlagRow(TabViewModel tab, MonitorFlag flag) : this(tab, flag.Kind == MonitorFlagKind.Problem,
        Loc.Get(flag.Kind == MonitorFlagKind.Question ? "monitor.row.question" : "monitor.row.problem"),
        tab.Parent is { } parent ? $"{parent.Name.Trim()} › {tab.Name.Trim()}" : tab.Name.Trim(), flag.Reason) { }

    public string AccessibleName => Loc.Format("monitor.row.name", TabName, KindText, Reason);
    public string Tip => Loc.Get(Tab.CanShowTerminal ? "monitor.flag.go" : "monitor.flag.peek");
}

/// <summary>One choice of how often AI monitoring runs while a tab works.</summary>
public sealed record MonitorIntervalChoice(int Minutes, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class TabViewModel
{
    private MonitorFlag? _monitorFlag;

    /// <summary>What AI monitoring flagged on this tab in its latest run (#666); null: nothing.</summary>
    internal MonitorFlag? MonitorFlag => _monitorFlag;
    public bool HasMonitorFlag => _monitorFlag is not null;
    public string MonitorFlagTip => _monitorFlag is { } f
        ? Loc.Format(f.Kind == MonitorFlagKind.Question ? "monitor.flag.question" : "monitor.flag.problem", f.Reason) + "\n" + Loc.Get(CanShowTerminal ? "monitor.flag.go" : "monitor.flag.peek")
        : "";
    public string MonitorFlagName => _monitorFlag is { } f ? Loc.Format("monitor.flag.name", Name.Trim(), f.Reason) : "";
    /// <summary>The same badge in the terminal view's pane header (#679), where the tab already shows: a click shows the AI summary.</summary>
    public string MonitorFlagPaneTip => _monitorFlag is { } f
        ? Loc.Format(f.Kind == MonitorFlagKind.Question ? "monitor.flag.question" : "monitor.flag.problem", f.Reason) + "\n" + Loc.Get("monitor.flag.show")
        : "";

    internal void SetMonitorFlag(MonitorFlag? flag)
    {
        if (Equals(_monitorFlag, flag)) return;
        _monitorFlag = flag;
        Raise(nameof(HasMonitorFlag)); Raise(nameof(MonitorFlagTip)); Raise(nameof(MonitorFlagName)); Raise(nameof(MonitorFlagPaneTip));
        _owner.MonitorFlagsChanged();
    }

    /// <summary>The question this tab was flagged with got an answer since the last run saw it (#707).</summary>
    internal bool MonitorQuestionAnswered { get; private set; }
    /// <summary>When the run under way at the answer started; null: none was.</summary>
    internal DateTimeOffset? MonitorAnsweredDuringRun { get; private set; }

    internal void RememberMonitorAnswer(DateTimeOffset? runningSince)
    {
        MonitorQuestionAnswered = true;
        MonitorAnsweredDuringRun = runningSince;
    }

    internal void ForgetMonitorAnswer()
    {
        MonitorQuestionAnswered = false;
        MonitorAnsweredDuringRun = null;
    }

    /// <summary>The user answered this tab, or its agent started working again (#707): a question flag goes.</summary>
    internal void AnsweredByUser() => _owner.MonitorQuestionAnswered(this);
}
