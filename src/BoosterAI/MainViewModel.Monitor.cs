using System.Globalization;

namespace BoosterAI;

/// <summary>
/// AI monitoring (#666): with Settings → AI assistance → AI-övervakning on, the shared assistant (<see cref="IAssistant"/>, #665)
/// gets a trimmed context of the open tabs (<see cref="MonitorContext"/>) when <see cref="MonitorSchedule"/> says a run is due,
/// and answers with a short summary and the tabs that need the user (<see cref="MonitorAnswer"/>). The summary shows as a line on
/// the main page, in the terminal view's top row and in the usage views (<see cref="MonitorSummaryView"/>); a flagged tab gets a
/// marker and, through the usual notification settings, a notification, but not again while the next run flags it the same way.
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
    private DateTimeOffset? _monitorSummaryAt;
    private DateTimeOffset? _monitorLastRun;
    private string? _monitorError;

    /// <summary>The latest summary; null before the first successful run and after switching off.</summary>
    public string? MonitorSummary => _monitorSummary;
    /// <summary>The summary line shows: monitoring is on, its line is not hidden and there is a summary.</summary>
    public bool ShowMonitorSummary => _cfg.AssistantMonitor && _cfg.AssistantMonitorLine && _monitorSummary is not null;
    /// <summary>When the summary was made, as the line shows it ("kl. 14:32").</summary>
    public string MonitorSummaryTime => _monitorSummaryAt is { } at ? Loc.Format("monitor.line.at", MonitorClockText(at)) : "";
    public string MonitorSummaryTip => _monitorSummary is null ? "" : _monitorSummary + "\n" + Loc.Format("monitor.line.tip", MonitorClockText(_monitorSummaryAt!.Value));
    public string MonitorSummaryName => _monitorSummary is null ? "" : Loc.Format("monitor.line.name", _monitorSummary, MonitorSummaryTime);

    /// <summary>Settings → AI assistance: the last run and its error, or what monitoring waits for.</summary>
    public string MonitorStatusText =>
        !_cfg.AssistantMonitor ? Loc.Get("monitor.status.off")
        : _monitorSchedule.Running ? Loc.Get("monitor.status.running")
        : _monitorLastRun is not { } last ? Loc.Format("monitor.status.never", MonitorMinutesText(_cfg.AssistantMonitorMinutes))
        : _monitorError is { } error ? Loc.Format("monitor.status.failed", MonitorClockText(last), Loc.Get("monitor.error." + error))
        : Loc.Format("monitor.status.last", MonitorClockText(last));
    public bool MonitorHasError => _cfg.AssistantMonitor && !_monitorSchedule.Running && _monitorLastRun is not null && _monitorError is not null;

    /// <summary>The summary line's switch (Settings → AI assistance); its × turns it off. Flags and notifications go on regardless.</summary>
    public bool AssistantMonitorLine
    {
        get => _cfg.AssistantMonitorLine;
        set { if (_cfg.AssistantMonitorLine == value) return; _cfg.AssistantMonitorLine = value; Raise(); Raise(nameof(ShowMonitorSummary)); }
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

    /// <summary>The summary line's ×: hides the line everywhere until it is turned on again in Settings.</summary>
    internal void HideMonitorSummary()
    {
        AssistantMonitorLine = false;
        ShowStatus(Loc.Get("monitor.line.hidden"));
    }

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
        if (_cfg.AssistantMonitor != wasOn) MonitorSwitched();
        else { ApplyMonitorInterval(); RaiseMonitor(); }
        Raise(nameof(MonitorInterval));
        Raise(nameof(AssistantMonitorLine));
    }

    private void StopMonitor()
    {
        _monitorCancel?.Cancel();
        _monitorCancel = null;
        _monitorSchedule.Reset();
        _monitorSummary = null;
        _monitorSummaryAt = null;
        _monitorError = null;
        foreach (var tab in Tabs) tab.SetMonitorFlag(null);
    }

    private void RaiseMonitor()
    {
        foreach (var name in new[] { nameof(MonitorSummary), nameof(ShowMonitorSummary), nameof(MonitorSummaryTime), nameof(MonitorSummaryTip),
            nameof(MonitorSummaryName), nameof(MonitorStatusText), nameof(MonitorHasError) }) Raise(name);
    }

    /// <summary>An event the summary should cover (a question, an approval, idle detection, done or blocked); nothing while off.</summary>
    internal void MonitorEvent()
    {
        if (_cfg.AssistantMonitor) _monitorSchedule.Request();
    }

    /// <summary>The tabs monitoring describes: AI tabs whose CLI runs, or ended with an error, and are not closing.</summary>
    internal IReadOnlyList<TabViewModel> MonitoredTabs() =>
        Tabs.Where(t => t.IsAi && t.Session is not null && t.TrackId is not null && !t.IsClosing && !t.Restarting && (t.IsRunning || t.IsExitError)).ToList();

    /// <summary>Every status poll: starts a run when one is due. Does nothing while monitoring is off.</summary>
    internal void MonitorTick()
    {
        if (!_cfg.AssistantMonitor || _disposed || IsClosingAll) return;
        var tabs = MonitoredTabs();
        var working = tabs.Any(t => t.IsRunning && t.Activity is Activity.Busy or Activity.Working);
        var now = Clock();
        if (!_monitorSchedule.Due(now, tabs.Count > 0, working)) return;
        StartMonitorRun(tabs, now);
    }

    private void StartMonitorRun(IReadOnlyList<TabViewModel> tabs, DateTimeOffset now)
    {
        var channelOn = _cfg.TabStatusChannel;
        var snapshot = tabs.Select((row, i) => (Row: row, Session: row.Session!, Id: row.TrackId!, CliStart: row.CliStartAt, Running: row.IsRunning,
            Tab: new MonitorTab(i + 1, row.Parent is { } parent ? $"{parent.Name.Trim()} › {row.Name.Trim()}" : row.Name.Trim(), row.Directory,
            row.LaunchedAs?.Llm ?? row.Llm, row.LaunchedAs?.Model ?? row.Model, MonitorState(row),
            channelOn ? row.Channel : TabChannelState.Empty))).ToList();
        var instruction = MonitorContext.Instruction(Loc.Language == "sv" ? "Swedish" : "English");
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
                var input = await Task.Run(() => MonitorContext.Compose(snapshot.Select(s =>
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    IReadOnlyList<string> lines;
                    try { lines = screen(s.Session, s.Id); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lines = []; }
                    return (s.Tab, lines);
                }).ToList(), VoiceContext.KnownSecrets()), cancel.Token);
                var text = await assistant.AskAsync(request with { Input = input }, cancel.Token);
                // Only the tabs the context described can be flagged: it holds at most MaxTabs of them (#675).
                answer = MonitorAnswer.Parse(text, Math.Min(snapshot.Count, MonitorContext.MaxTabs));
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
                // A tab whose session, track or CLI changed during the run (restarted, ended, closing) is not the one described (#675):
                // it gets no flag or notification, and a flag left from an earlier run goes.
                var monitored = MonitoredTabs();
                ApplyMonitorAnswer(answer, snapshot.Select(s => ReferenceEquals(s.Row.Session, s.Session) && s.Row.TrackId == s.Id
                    && s.Row.CliStartAt == s.CliStart && s.Row.IsRunning == s.Running && monitored.Contains(s.Row) ? s.Row : null).ToList());
            }
            RaiseMonitor();
        }
    }

    /// <summary>What BoosterAI knows of a tab's state, in the assistant's language (English).</summary>
    private static string MonitorState(TabViewModel row) =>
        row.AwaitingApproval ? "waiting for the user's approval in the terminal" + (row.ApprovalMessage is { Length: > 0 } m ? ": " + m : "")
        : row.IsExitError ? "the agent's CLI ended with an error"
        : row.Activity switch
        {
            Activity.Busy or Activity.Working => "working",
            Activity.Idle => "idle, waiting for input",
            Activity.Watching => "turn done, background work still running",
            _ => "running",
        };

    /// <summary>
    /// Shows a run's answer: the summary, and a marker on each flagged tab of the run. A tab flagged as in the previous run (the same
    /// kind) keeps its marker without a new notification; a new or changed flag notifies once, through the usual settings.
    /// A null row is a tab of the run that is no longer the one described (#675): it is skipped, and so loses any marker.
    /// </summary>
    internal void ApplyMonitorAnswer(MonitorAnswer answer, IReadOnlyList<TabViewModel?> rows)
    {
        _monitorSummary = answer.Summary;
        _monitorSummaryAt = Clock();
        foreach (var tab in Tabs.Where(t => !rows.Contains(t))) tab.SetMonitorFlag(null);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null || !Tabs.Contains(row)) continue;
            var flag = answer.Flags.FirstOrDefault(f => f.Tab == i + 1);
            var before = row.MonitorFlag;
            row.SetMonitorFlag(flag);
            if (flag is null || before?.Kind == flag.Kind) continue;
            if (_cfg.Notifications && AllowInfoNotification())
                ShowNotification(Loc.Format(flag.Kind == MonitorFlagKind.Question ? "monitor.notify.question" : "monitor.notify.problem", row.Name.Trim()), flag.Reason, false);
        }
    }

    /// <summary>For --screenshot --fake-monitor: an invented summary and one flagged sample tab; nothing runs, no notification.</summary>
    internal void ShowSampleMonitor()
    {
        ShowNotification = (_, _, _) => { };
        _cfg.AssistantMonitor = true;
        _cfg.AssistantMonitorLine = true;
        var sv = Loc.Language == "sv";
        var rows = Tabs.Where(t => t.Enabled && t.IsAi).ToList();
        var flags = rows.Count > 1
            ? new[] { new MonitorFlag(2, MonitorFlagKind.Question, sv ? "Väntar på besked om vilken gren rättelsen ska till." : "Waiting to hear which branch the fix goes into.") }
            : [];
        _monitorLastRun = Clock();
        ApplyMonitorAnswer(new(sv
            ? "Två flikar arbetar vidare med testerna och dokumentationen; en väntar på ditt besked om grenen."
            : "Two tabs are moving on with the tests and the docs; one is waiting for your call on the branch.", flags), rows);
        Raise(nameof(AssistantMonitor));
        RaiseMonitor();
    }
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

    internal void SetMonitorFlag(MonitorFlag? flag)
    {
        if (Equals(_monitorFlag, flag)) return;
        _monitorFlag = flag;
        Raise(nameof(HasMonitorFlag)); Raise(nameof(MonitorFlagTip)); Raise(nameof(MonitorFlagName));
    }
}
