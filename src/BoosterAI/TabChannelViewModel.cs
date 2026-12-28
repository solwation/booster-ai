using System.Globalization;
using System.Text.Json.Nodes;

namespace BoosterAI;

/// <summary>
/// The tab status channel in the main window (#249): the agent's latest status under the row, a question badge on the tab
/// and its project, and the questions with their answers. Read at every status poll (TabSession.ReadChannel); nothing is
/// shown while the TabStatusChannel setting is off.
/// </summary>
public sealed partial class TabViewModel
{
    private TabChannelState _channel = TabChannelState.Empty;
    private List<QuestionViewModel> _questions = [];
    /// <summary>Questions removed because they went stale (question id and event time, #328); they stay away until the tab restarts.</summary>
    private readonly HashSet<(string Id, long At)> _dismissed = [];

    internal TabChannelState Channel => _channel;
    internal MainViewModel Owner => _owner;

    /// <summary>Takes a new reading of the channel; question view models (and their typed answers) are kept while the question stays open.</summary>
    internal void SetChannel(TabChannelState state)
    {
        var statusChanged = _channel.Status != state.Status;
        var noticeChanged = _channel.NoticeReadAt != state.NoticeReadAt;
        _channel = state;
        var open = new List<QuestionViewModel>();
        foreach (var q in state.Open)
        {
            if (_dismissed.Contains((q.Id, q.At))) continue;
            // Each reading parses new records (and option lists): match by id and event time, the question's identity.
            var view = _questions.FirstOrDefault(v => v.Question.Id == q.Id && v.Question.At == q.At) ?? new QuestionViewModel(this, q);
            // A question that can no longer be answered is removed at once (#328): nobody has to put it away.
            if (view.IsStale) { _dismissed.Add((q.Id, q.At)); continue; }
            open.Add(view);
        }
        if (state.Open.Count == 0 && state.Status is null) _dismissed.Clear();
        var changed = !open.SequenceEqual(_questions);
        if (changed)
            foreach (var removed in _questions.Except(open)) removed.Retire();
        _questions = open;
        UpdateStatusSeen(); // Clear the previous status's expiry before announcing its replacement.
        if (statusChanged) RaiseAgentStatus();
        UpdateIssueRows();
        if (noticeChanged && SaveNotice is not null) RaiseStatusTexts();
        if (changed) RaiseQuestions();
        RaiseStatusStale();
    }

    /// <summary>
    /// Why a shown status no longer describes the tab (#288), or <see cref="StatusStaleness.Current"/>. Blocked and a tab with
    /// an open question stay current: they wait for the user. Otherwise a status older than the reminder threshold is old, and
    /// after <see cref="StatusMismatchGrace"/> one that disagrees with the tab's activity is stale: working while the tab is
    /// idle (or a one-shot run watches), done or idle while a turn runs. CPU-only work (Activity.Working) and Unknown disagree with nothing.
    /// </summary>
    internal static StatusStaleness Staleness(AgentStatus status, Activity activity, bool openQuestion, DateTimeOffset now)
    {
        if (status.State == AgentState.Blocked || openQuestion) return StatusStaleness.Current;
        var age = now - DateTimeOffset.FromUnixTimeMilliseconds(status.At);
        if (age >= TabChannelAgent.StatusReminderAfter) return StatusStaleness.Old;
        if (age < StatusMismatchGrace) return StatusStaleness.Current;
        if (status.State == AgentState.Working && activity is Activity.Idle or Activity.Watching) return StatusStaleness.NotWorking;
        if (status.State is AgentState.Done or AgentState.Idle && activity == Activity.Busy) return StatusStaleness.WorkingAgain;
        return StatusStaleness.Current;
    }

    /// <summary>
    /// A status is not called stale for disagreeing with the tab's activity this soon: the agent reports done just before its
    /// turn ends, and working just before its first tool call.
    /// </summary>
    internal static readonly TimeSpan StatusMismatchGrace = TimeSpan.FromSeconds(20);

    private StatusStaleness CurrentStaleness => ShownAgentStatus is { } s ? Staleness(s, Activity, _questions.Count > 0, _owner.Clock()) : StatusStaleness.Current;
    /// <summary>The status line is dimmed and says its age (#288).</summary>
    public bool AgentStatusStale => CurrentStaleness != StatusStaleness.Current;
    private (bool Stale, string Age) _staleShown = (false, "");

    /// <summary>At every poll: the age in a stale line moves on, and activity or time can make a status stale.</summary>
    private void RaiseStatusStale()
    {
        UpdateIssueRows();
        var shown = (AgentStatusStale, AgentStatusAge);
        if (shown == _staleShown) return;
        _staleShown = shown;
        foreach (var n in new[] { nameof(AgentStatusStale), nameof(AgentStatusAge), nameof(AgentStatusTip), nameof(AgentStatusName), nameof(ShowIssueBadge), nameof(ShowTerminalStatus), nameof(ShowTerminalStatusRow) }) Raise(n);
    }

    /// <summary>How long a seen status stays before the block hides (#271).</summary>
    internal static readonly TimeSpan StatusSeenHideAfter = TimeSpan.FromSeconds(60);
    private (AgentState State, string Text, int? ActiveIssues)? _seenKey;
    private DateTimeOffset? _seenSince;
    private bool _statusExpired;

    /// <summary>
    /// Counts a status as seen from when the main window has focus; 60 s later it hides, unless it is blocked or the tab has an
    /// open question. A new text, count or state shows it again and restarts; the same text re-read does not. Runs at every poll and on focus change.
    /// </summary>
    internal void UpdateStatusSeen()
    {
        var before = ShowAgentStatus;
        (AgentState, string, int?)? key = ShownAgentStatus is { } s ? (s.State, s.Text, s.ActiveIssues) : null;
        if (key != _seenKey) { _seenKey = key; _seenSince = null; _statusExpired = false; }
        var now = _owner.Clock();
        if (key is not null && _seenSince is null && _owner.MainWindowFocused) _seenSince = now;
        if (_seenSince is { } since && now - since >= StatusSeenHideAfter) _statusExpired = true;
        if (before != ShowAgentStatus) { Raise(nameof(ShowAgentStatus)); Raise(nameof(ShowTerminalStatus)); Raise(nameof(ShowTerminalStatusRow)); }
    }

    /// <summary>The status block is shown: there is a status and it is not seen-and-expired; blocked status and open questions always show.</summary>
    public bool ShowAgentStatus => HasAgentStatus && (!_statusExpired || AgentBlocked || _questions.Count > 0);

    /// <summary>
    /// A fresh Orchestra count remains in the pane title after the status line expires (#745).
    /// </summary>
    public bool ShowIssueBadge => ActiveIssues.HasValue && !AgentStatusStale;
    public bool ShowTerminalStatus => ShowAgentStatus && !AgentStatusStale;

    /// <summary>The tab's state, name or the setting changed: status visibility, staleness and texts follow.</summary>
    internal void RaiseChannel()
    {
        UpdateStatusSeen();
        RaiseAgentStatus();
        RaiseStatusStale();
        RemoveStaleQuestions();
        foreach (var q in _questions)
        {
            if (!_owner.TabStatusChannel) q.DismissNotifications();
            q.RaiseStale();
        }
        RaiseQuestions();
    }

    /// <summary>
    /// Removes the questions that went stale since the last reading (#328): the tab closed or its CLI ended, or the asker
    /// stopped waiting. They are remembered as removed, so the next reading of the same track does not bring them back.
    /// </summary>
    private void RemoveStaleQuestions()
    {
        var stale = _questions.Where(q => q.IsStale).ToList();
        if (stale.Count == 0) return;
        foreach (var q in stale)
        {
            _dismissed.Add((q.Question.Id, q.Question.At));
            q.Retire();
        }
        _questions = _questions.Except(stale).ToList();
    }

    /// <summary>The agent's latest status while its CLI runs and the setting is on; null otherwise.</summary>
    private AgentStatus? ShownAgentStatus => _owner.TabStatusChannel && _state is TabState.Running && _channel.Status is { } s ? s : null;
    public bool HasAgentStatus => ShownAgentStatus is not null;
    public int? ActiveIssues => ShownAgentStatus?.ActiveIssues;
    /// <summary>The issues the agent reported with its count (#769).</summary>
    internal IReadOnlyList<int> ReportedIssues => ShownAgentStatus?.Issues ?? IssueNumbers.None;
    public string IssueCountLabel => ActiveIssues is int n ? Loc.FormatCount("agent.status.issues", n) : "";
    /// <summary>The count, the reported issues' numbers and what a click does (#769).</summary>
    public string IssueCountTip => ActiveIssues is null ? "" : IssueCountLabel
        + (ReportedIssues.Count > 0 ? ": " + string.Join(", ", ReportedIssues.Take(10).Select(n => "#" + n.ToString(CultureInfo.InvariantCulture))) : "")
        + "\n" + Loc.Get("issues.show");
    private string AgentStateLabel => ShownAgentStatus is { } s
        ? Loc.Get("agent.state." + s.State.ToString().ToLowerInvariant()) : "";
    private string StateWithCount => ActiveIssues.HasValue ? AgentStateLabel + " · " + IssueCountLabel : AgentStateLabel;
    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    private string StatusLine(string label) => ShownAgentStatus is { } s && !string.IsNullOrWhiteSpace(s.Text)
        ? Loc.Format("agent.status.line", label, OneLine(s.Text)) : label;
    public string AgentStatusText => StatusLine(StateWithCount);
    public string TerminalStatusText => StatusLine(AgentStateLabel);
    /// <summary>A stale status's age beside the line (#288), "för 12 min sedan", never cut with it; "" while it is current.</summary>
    public string AgentStatusAge => ShownAgentStatus is { } s && AgentStatusStale
        ? HumanTime.Since(DateTimeOffset.FromUnixTimeMilliseconds(s.At), _owner.Clock()) : "";
    public string AgentStatusTip => ShownAgentStatus is { } s
        ? Loc.Format("agent.status.tip", StateWithCount, DayTime(s.At))
            + (CurrentStaleness switch
            {
                StatusStaleness.Old => "\n" + Loc.Format("agent.status.stale.old", TabChannelAgent.StatusReminderMinutes),
                StatusStaleness.NotWorking => "\n" + Loc.Get("agent.status.stale.idle"),
                StatusStaleness.WorkingAgain => "\n" + Loc.Get("agent.status.stale.busy"),
                _ => "",
            })
            + (s.Text.Trim().Length > 0 ? "\n" + s.Text.Trim() : "")
        : "";
    public string AgentStatusName => ShownAgentStatus is null ? ""
        : AgentStatusStale ? Loc.Format("agent.status.name.stale", Name, AgentStatusText, AgentStatusAge)
        : Loc.Format("agent.status.name", Name, AgentStatusText);
    public bool AgentDone => ShownAgentStatus?.State == AgentState.Done;
    public bool AgentBlocked => ShownAgentStatus?.State == AgentState.Blocked;
    public bool AgentWorking => ShownAgentStatus?.State == AgentState.Working;
    public bool AgentIdle => ShownAgentStatus?.State == AgentState.Idle;

    private void RaiseAgentStatus()
    {
        foreach (var n in new[] { nameof(HasAgentStatus), nameof(ShowAgentStatus), nameof(AgentStatusText), nameof(AgentStatusTip), nameof(AgentStatusName),
            nameof(AgentDone), nameof(AgentBlocked), nameof(AgentWorking), nameof(AgentIdle), nameof(AgentStatusStale), nameof(AgentStatusAge),
            nameof(ActiveIssues), nameof(IssueCountLabel), nameof(IssueCountTip), nameof(ShowIssueBadge), nameof(TerminalStatusText),
            nameof(ShowTerminalStatus), nameof(ShowTerminalStatusRow) }) Raise(n);
    }

    /// <summary>
    /// The open questions the badge stands for: the tab's own, and on a project also its subtabs' ("on the tab and its project").
    /// Empty while the setting is off.
    /// </summary>
    public IReadOnlyList<QuestionViewModel> GroupQuestions => !_owner.TabStatusChannel ? []
        : IsProject ? _questions.Concat(_owner.Tabs.Where(t => t.Parent == this).SelectMany(t => t._questions)).ToList()
        : _questions.ToList();
    internal IReadOnlyList<QuestionViewModel> OwnQuestions => _owner.TabStatusChannel ? _questions : [];
    /// <summary>The tab's own open questions, which its embedded terminal view shows and answers (#386); a project's subtabs have their own view.</summary>
    public IReadOnlyList<QuestionViewModel> TerminalQuestions => OwnQuestions.ToList();
    public bool HasTerminalQuestions => OwnQuestions.Count > 0;
    public bool ShowTerminalStatusRow => ShowTerminalStatus || HasTerminalQuestions;
    public string TerminalQuestionIndicatorText => OwnQuestions.Count is var n && n > 0 ? Loc.FormatCount("terminal.question.indicator", n) : "";
    public string TerminalQuestionBadgeText => OwnQuestions.Count is var n && n > 1 ? "?" + n.ToString(CultureInfo.InvariantCulture) : "?";
    public string TerminalQuestionTip => OwnQuestions switch
    {
        [] => "",
        [var only] => Short(only.Text) + "\n" + Loc.Get("terminal.question.indicator.tip"),
        var all => Loc.FormatCount("question.badge.tip", all.Count) + "\n" + Loc.Get("terminal.question.indicator.tip"),
    };
    public bool HasQuestionBadge => GroupQuestions.Count > 0;
    public string QuestionBadgeText => GroupQuestions.Count is var n && n > 1 ? "?" + n.ToString(CultureInfo.InvariantCulture) : "?";
    public string QuestionBadgeTip => GroupQuestions switch
    {
        [] => "",
        [var only] => (only.Tab != this ? only.Tab.Name.Trim() + ": " : "") + Short(only.Text),
        var all => Loc.FormatCount("question.badge.tip", all.Count),
    };
    public string QuestionBadgeName
    {
        get
        {
            var n = GroupQuestions.Count;
            return Loc.Format(n == 1 ? "question.badge.name.one" : "question.badge.name.other", n, Name.Trim());
        }
    }

    private static string Short(string text) => OneLine(text) is var line && line.Length > 160 ? line[..159] + "…" : line;

    private void RaiseQuestions()
    {
        foreach (var n in new[] { nameof(GroupQuestions), nameof(HasQuestionBadge), nameof(QuestionBadgeText),
            nameof(QuestionBadgeTip), nameof(QuestionBadgeName), nameof(TerminalQuestions), nameof(HasTerminalQuestions),
            nameof(ShowTerminalStatusRow), nameof(TerminalQuestionIndicatorText), nameof(TerminalQuestionBadgeText), nameof(TerminalQuestionTip) }) Raise(n);
        Parent?.RaiseQuestions();
    }

    /// <summary>Why the tab's questions can no longer be answered; null while its CLI runs (or is starting).</summary>
    internal bool CanAnswerQuestions => _state is TabState.Running or TabState.Starting && Session is not null && Track is not null;
}

/// <summary>Whether the agent's shown status still describes its tab (#288); see TabViewModel.Staleness.</summary>
public enum StatusStaleness { Current, Old, NotWorking, WorkingAgain }

/// <summary>One open question of a tab (#249): the options as buttons and free text when allowed.</summary>
public sealed class QuestionViewModel : Observable
{
    private string _freeText = "";
    private string _message = "";
    private bool _sending, _answered;

    internal QuestionViewModel(TabViewModel tab, TabQuestion question)
    {
        Tab = tab;
        Question = question;
        Options = question.Options.Select(o => new QuestionOption(this, o)).ToList();
    }

    public TabViewModel Tab { get; }
    internal TabQuestion Question { get; }
    public string Text => Question.Text;
    public IReadOnlyList<QuestionOption> Options { get; }
    public bool HasOptions => Options.Count > 0;
    public bool Free => Question.Free;
    /// <summary>"Atlas · claude · i dag 14:20": who asks, and when.</summary>
    public string Header => $"{Tab.Name.Trim()} · {Loc.Display("llm", Tab.Llm)} · {HumanTime.Day(DateTimeOffset.FromUnixTimeMilliseconds(Question.At), DateTimeOffset.UtcNow)}";

    /// <summary>
    /// The question cannot be answered any more: its tab closed (or its CLI ended), or the asker stopped waiting. The tab
    /// removes it at its next reading or state change (#328); until then its answer controls are disabled.
    /// </summary>
    private bool _retired;
    private List<Action>? _dismissNotifications;

    internal bool IsStale => _retired || !Tab.CanAnswerQuestions
        || Question.ExpiresAt is { } expires && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expires;

    public bool CanAnswer => !IsStale && !_sending && !_answered;
    public string FreeText
    {
        get => _freeText;
        set { if (Set(ref _freeText, value ?? "")) Raise(nameof(CanSend)); }
    }
    public bool CanSend => CanAnswer && Free && FreeText.Trim().Length > 0;
    public string Message { get => _message; private set { if (Set(ref _message, value)) Raise(nameof(HasMessage)); } }
    public bool HasMessage => Message.Length > 0;

    public string FreeTextName => Loc.Format("question.free.name", Tab.Name.Trim());
    public string SendName => Loc.Format("question.send.name", Tab.Name.Trim());
    public string PanelName => Loc.Format("question.name", Tab.Name.Trim(), Text);

    /// <summary>The user closed the terminal view's popup without answering (#777): it does not open by itself for this question again, in any window.</summary>
    internal bool PutAside { get; set; }

    internal void TrackNotification(Action? dismiss)
    {
        if (dismiss is not null) (_dismissNotifications ??= []).Add(dismiss);
    }

    internal void DismissNotifications()
    {
        if (_dismissNotifications is not { } callbacks) return;
        _dismissNotifications = null;
        foreach (var dismiss in callbacks) dismiss();
    }

    internal void Retire()
    {
        _retired = true;
        DismissNotifications();
        RaiseStale();
    }

    internal void RaiseStale()
    {
        foreach (var n in new[] { nameof(CanAnswer), nameof(CanSend), nameof(Header) }) Raise(n);
        foreach (var o in Options) o.RaiseCanAnswer();
    }

    /// <summary>
    /// Sends <paramref name="text"/> as the answer, once: a second click (or Enter) while or after it is written does nothing.
    /// Null when nothing was sent (stale, already sent, or empty).
    /// </summary>
    public AnswerResult? Answer(string text)
    {
        if (!CanAnswer || text.Trim().Length == 0) return null;
        _sending = true;
        RaiseStale();
        var result = Tab.Owner.AnswerQuestion(this, text);
        _sending = false;
        _answered = result is AnswerResult.Answered or AnswerResult.AlreadyAnswered or AnswerResult.UnknownQuestion;
        Message = result switch
        {
            AnswerResult.Answered => "",
            AnswerResult.AlreadyAnswered => Loc.Get("question.result.already"),
            AnswerResult.UnknownQuestion => Loc.Get("question.result.unknown"),
            AnswerResult.Invalid => Loc.Get("question.result.invalid"),
            _ => Loc.Get("question.result.failed"),
        };
        RaiseStale();
        return result;
    }

    public AnswerResult? SendFreeText() => CanSend ? Answer(FreeText) : null;
}

/// <summary>An option button of a question; its accessible name says it answers.</summary>
public sealed class QuestionOption(QuestionViewModel owner, string text) : Observable
{
    public QuestionViewModel Owner { get; } = owner;
    public string Text { get; } = text;
    public string Name => Loc.Format("question.option.name", Text);
    public bool CanAnswer => Owner.CanAnswer;
    internal void RaiseCanAnswer() => Raise(nameof(CanAnswer));
    public AnswerResult? Choose() => Owner.Answer(Text);
}

public sealed partial class MainViewModel
{
    /// <summary>Events from before this BoosterAI started do not notify: a recovered tab's old question shows its badge only.</summary>
    internal long ChannelNotifyAfter { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    /// <summary>How a channel notification is shown (title, body, opens the question); tests and screenshots replace it.</summary>
    internal Action<string, string, bool> ShowNotification { get; set; } = Notifier.Show;
    internal Func<string, string, Action?> ShowQuestionNotification { get; set; } = Notifier.ShowQuestion;
    private readonly HashSet<string> _channelNotified = [];
    /// <summary>True while the BoosterAI main window has focus: a changed status then is seen and never notifies (#270).</summary>
    internal bool MainWindowFocused { get; set; }
    /// <summary>
    /// Whether the main window is visible to the user (shown, not minimized, not fully covered; #325). The window sets the
    /// real probe; the default says not visible, so notifications behave as before. Called on the UI thread or marshalled to it.
    /// </summary>
    internal Func<bool> WindowVisible { get; set; } = () => false;

    private bool Visible()
    {
        try { return WindowVisible(); }
        catch (Exception) { return false; }
    }

    /// <summary>False while the window is visible to the user: Info notifications and their sounds are skipped and not recorded as sent (#325, <see cref="NotificationPolicy"/>).</summary>
    /// <param name="ignoreFocus">The automatic model switch notifies also when focused (#279): only the unfocused visible window is skipped.</param>
    internal bool AllowInfoNotification(bool ignoreFocus = false) =>
        ignoreFocus && MainWindowFocused || NotificationPolicy.Allow(NotifyKind.Info, MainWindowFocused, Visible());

    /// <summary>The clock of the status-text throttle; tests replace it.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    internal static readonly TimeSpan StatusNotifyInterval = TimeSpan.FromMinutes(1);
    private sealed class StatusNotifyState { public string? Seen; public string? Pending; public DateTimeOffset LastNotified = DateTimeOffset.MinValue; }
    private readonly Dictionary<string, StatusNotifyState> _statusNotify = [];

    /// <summary>The window got or lost focus; text that changed while it was unfocused but is still throttled is dropped on focus, as the user sees it now.</summary>
    internal void SetMainWindowFocused(bool focused)
    {
        MainWindowFocused = focused;
        if (focused) foreach (var st in _statusNotify.Values) st.Pending = null;
        foreach (var t in Tabs) t.UpdateStatusSeen();
    }

    /// <summary>
    /// A new status text while the window is unfocused notifies at most once a minute per tab with the latest text; a change
    /// seen while focused, a text from before this start and a repeated text never notify (#270).
    /// </summary>
    private void NotifyStatusText(TabViewModel row, string key, AgentStatus? status)
    {
        if (!_statusNotify.TryGetValue(key, out var st)) _statusNotify[key] = st = new();
        var now = Clock();
        if (status is { Text: var raw } && status.At >= ChannelNotifyAfter && raw.Trim() is { Length: > 0 } text && text != st.Seen)
        {
            st.Seen = text;
            st.Pending = MainWindowFocused || status.State is AgentState.Done or AgentState.Blocked ? null : text;
        }
        if (st.Pending is not { } pending || MainWindowFocused || now - st.LastNotified < StatusNotifyInterval) return;
        st.Pending = null;
        // Visible but unfocused (#325): dropped, and not counted as sent, so it neither queues nor delays the next text.
        if (!AllowInfoNotification()) return;
        st.LastNotified = now;
        if (_cfg.Notifications) ShowNotification(Loc.Format("notify.agent.status", row.Name.Trim()), pending, false);
    }
    /// <summary>The tab whose question was notified last; a click on a notification opens its questions.</summary>
    private TabViewModel? _latestQuestionTab;

    internal void RaiseChannels()
    {
        foreach (var t in Tabs) t.RaiseChannel();
    }

    /// <summary>A poll's reading of a tab's channel: shows it, and notifies a new question or a new done/blocked status once.</summary>
    internal void UpdateChannel(TabViewModel row, TabChannelState state)
    {
        row.SetChannel(state);
        ObserveDoneTargetChannel(row, state);
        if (!_cfg.TabStatusChannel || row.TrackId is not { } id) return;
        foreach (var receipt in AnswerReceipts) receipt.Observe(row, Environment.TickCount64);
        DeliverMessages(row, state);
        var key = (row.Session?.Directory ?? "") + "/" + id;
        NotifyStatusText(row, key, state.Status);
        foreach (var question in row.OwnQuestions)
        {
            var q = question.Question;
            if (q.At < ChannelNotifyAfter || !_channelNotified.Add($"{key}/q/{q.Id}/{q.At}")) continue;
            MonitorEvent();
            _latestQuestionTab = row;
            QuestionNotified();
            // A question needs the user, so like its notification the sound ignores window visibility (#325, #564).
            PlaySound(SoundEffect.Question);
            if (_cfg.Notifications)
                question.TrackNotification(ShowQuestionNotification(Loc.Format("notify.question", row.Name.Trim()), q.Text));
        }
        if (state.Status is { State: AgentState.Done or AgentState.Blocked } s && s.At >= ChannelNotifyAfter && _channelNotified.Add($"{key}/s/{s.At}"))
        {
            MonitorEvent();
            var question = row.OwnQuestions.FirstOrDefault();
            if (question is not null) { _latestQuestionTab = row; QuestionNotified(); }
            var isDone = s.State == AgentState.Done;
            // Done/blocked with an open question opens it; without one it is plain information (#325, #627, #639).
            if (isDone && question is null && (!_cfg.IdleNotifications || IdleNoticeJustSent(row, Clock()))) return;
            var title = Loc.Format(isDone ? "notify.agent.done" : "notify.agent.blocked", row.Name.Trim());
            var body = s.Text.Trim().Length > 0 ? s.Text.Trim() : Loc.Get("agent.state." + s.State.ToString().ToLowerInvariant());
            if (question is not null)
            {
                if (_cfg.Notifications) question.TrackNotification(ShowQuestionNotification(title, body));
            }
            else if (AllowInfoNotification())
            {
                if (_cfg.Notifications)
                {
                    if (isDone) DoneNotified(row);
                    ShowNotification(title, body, isDone);
                }
                if (isDone && !IdleSoundJustPlayed(row, Clock())) PlaySound(SoundEffect.Finished);
            }
        }
    }

    /// <summary>The row whose questions a notification click opens: the latest notified one while it has an answerable question, else the first.</summary>
    internal TabViewModel? QuestionTarget() =>
        _latestQuestionTab is { } latest && Tabs.Contains(latest) && latest.OwnQuestions.Any(q => !q.IsStale) ? latest
        : Tabs.FirstOrDefault(t => t.OwnQuestions.Any(q => !q.IsStale));

    /// <summary>Writes the answer through the channel (TabSession.Answer: once, atomically) and reads the tab's channel again.</summary>
    internal AnswerResult AnswerQuestion(QuestionViewModel question, string text)
    {
        var tab = question.Tab;
        if (tab.Session is not { } session || tab.TrackId is not { } id) return AnswerResult.Failed;
        AnswerResult result;
        long answerAt;
        try { result = session.Answer(id, question.Question.Id, text, question.Question.At, out answerAt); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return AnswerResult.Failed; }
        if (result is AnswerResult.Answered or AnswerResult.AlreadyAnswered or AnswerResult.UnknownQuestion)
            tab.SetChannel(session.ReadChannel(id));
        if (result == AnswerResult.Answered)
        {
            ShowStatus(Loc.Format("question.result.sent", tab.Name.Trim(), OneLine(text)));
            AnswerSaved(tab, question.Question, answerAt);
        }
        return result;
    }

    private static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length > 80 ? line[..79] + "…" : line;
    }

    /// <summary>
    /// For --screenshot --fake-channel status|question|answered|cancelled|stale-status (#249, #288): a real session in a temporary folder with invented
    /// events in the v1 format, read and answered through the real channel code; returns the folder (the caller removes it)
    /// and the row whose question panel to show. Nothing starts; no notification is shown.
    /// </summary>
    internal (string Root, TabViewModel? QuestionRow) ShowSampleChannel(string stage)
    {
        ShowNotification = (_, _, _) => { };
        ShowQuestionNotification = (_, _) => null;
        var root = Directory.CreateTempSubdirectory("boosterai-shot-channel").FullName;
        var session = new TabSession(root, DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        long Ago(int minutes) => now.AddMinutes(-minutes).ToUnixTimeMilliseconds();
        var sv = Loc.Language == "sv";
        static string Status(long at, string state, string text) => new JsonObject
        {
            ["v"] = 1, ["at"] = at, ["kind"] = "status", ["state"] = state, ["text"] = text,
        }.ToJsonString() + "\n";
        static string Question(long at, string id, string text, string[] options, bool free) => new JsonObject
        {
            ["v"] = 1, ["at"] = at, ["kind"] = "question", ["id"] = id, ["text"] = text,
            ["options"] = new JsonArray(options.Select(option => (JsonNode?)option).ToArray()),
            ["free"] = free, ["receipt"] = true, ["format"] = "markdown",
        }.ToJsonString() + "\n";
        (TabState State, Activity Activity, string Events)[] samples =
        [
            (TabState.Running, Activity.Idle, Status(Ago(6), "done", sv ? "Klar med versionsanteckningarna, inget kvar att göra" : "Finished the release notes, nothing left to do")),
            (TabState.Running, Activity.Idle, Status(Ago(3), "blocked", sv ? "Behöver veta vilken gren rättelsen ska till" : "Need to know which branch the fix goes into")
                + (stage == "status" ? "" : Question(Ago(3), "q1", sv
                    ? "**Var ska rättelsen landa?**\n\nTesterna är gröna. Jag rekommenderar att vi börjar med `main` och tar med rättelsen i nästa ordinarie version.\n\n- `main` får ändringen i nästa version.\n- `release/2.4` behöver en separat testkörning före publicering."
                    : "**Where should the fix land?**\n\nTests passed. I recommend starting with `main` and including the fix in the next regular release.\n\n- `main` gets the change in the next release.\n- `release/2.4` needs a separate test run before publication.",
                    sv ? ["Bara main (rekommenderas)", "Båda grenarna\nKör även testerna för release/2.4 och vänta med publicering tills de är klara."]
                       : ["Only main (recommended)", "Both branches\nRun the release/2.4 tests too and wait for them before publishing."], true))),
            (TabState.Running, Activity.Working, Status(Ago(1), "working", sv ? "Kör integrationstesterna (steg 3 av 5), sedan hela testsviten mot testdatabasen och till sist checklistan inför versionen, som tar en stund"
                : "Running the integration tests (step 3 of 5), then the end-to-end suite against the test database and finally the release checklist, which takes a while")),
            (TabState.Closed, Activity.Unknown, stage == "status" ? "" : Question(Ago(40), "q1", sv ? "Ska den gamla byggcachen tas bort?" : "Delete the old build cache?", [sv ? "Ja" : "Yes", sv ? "Nej" : "No"], false)),
        ];
        // stale-status (#288): an old done, a blocked status that never turns stale, a working status older than the reminder
        // threshold on a working tab, and a recent working status on a tab that is idle.
        if (stage == "stale-status")
            samples =
            [
                (TabState.Running, Activity.Idle, Status(Ago(14), "done", sv ? "Klar med versionsanteckningarna, inget kvar att göra" : "Finished the release notes, nothing left to do")),
                (TabState.Running, Activity.Idle, Status(Ago(9), "blocked", sv ? "Behöver veta vilken gren rättelsen ska till" : "Need to know which branch the fix goes into")),
                (TabState.Running, Activity.Working, Status(Ago(12), "working", sv ? "Kör integrationstesterna (steg 3 av 5)" : "Running the integration tests (step 3 of 5)")),
                (TabState.Running, Activity.Idle, Status(Ago(2), "working", sv ? "Bygger dokumentationen" : "Building the documentation")),
            ];
        TabViewModel? questionRow = null;
        foreach (var (tab, sample) in Tabs.Where(t => t.Enabled && t.IsAi).Zip(samples))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: true);
            tab.SetState(sample.State, null, activity: sample.Activity);
            File.WriteAllText(Path.Combine(session.Directory, TabChannel.EventsFile(tab.TrackId!)), sample.Events);
            UpdateChannel(tab, session.ReadChannel(tab.TrackId!));
            if (questionRow is null && tab.OwnQuestions.Any(q => !q.IsStale)) questionRow = tab;
        }
        if (questionRow?.OwnQuestions.FirstOrDefault() is { } question)
        {
            if (stage is "answered" or "cancelled")
            {
                var response = new JsonObject
                {
                    ["v"] = 1, ["at"] = Ago(0), ["kind"] = stage == "answered" ? "answer-read" : "question-cancelled",
                    ["id"] = question.Question.Id, ["question_at"] = question.Question.At,
                };
                if (stage == "answered")
                {
                    question.Options[^1].Choose();
                    response["answer_at"] = questionRow.Channel.Answered.Single().Answer.At;
                }
                var track = questionRow.TrackId!;
                File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(track)), response.ToJsonString() + "\n");
                if (stage == "answered")
                    File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(track)),
                        Status(Ago(0), "working", sv ? "Kör tester på båda grenarna" : "Testing both branches"));
                UpdateChannel(questionRow, session.ReadChannel(track));
            }
        }
        return (root, stage == "question" ? questionRow : null);
    }
}
