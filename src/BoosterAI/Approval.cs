using System.ComponentModel;
using System.Globalization;

namespace BoosterAI;

/// <summary>
/// "Waiting for approval" (#295): claude's permission prompt in a tab waits for the user. Claude's Notification hook
/// (notification_type permission_prompt) logs "approval" in the tab log and the answer "resumed" (TabSession.HooksJson,
/// TabLog.ApprovalAt). The row shows an "!" badge where the status channel's "?" badge sits, its status says so, and a
/// system notification goes out once per prompt. A tab waiting for approval is not idle: auto-clear, the orchestra reload
/// and a restart waiting for the tab to become idle all hold off. codex and agy report no such prompt (see docs/DETAILS.md).
/// </summary>
public sealed partial class TabViewModel
{
    private long? _approvalAt;
    private string? _approvalMessage;

    /// <summary>When the open permission prompt was reported (epoch-ms); null: none, or the CLI does not run.</summary>
    internal long? ApprovalAt => _approvalAt;
    /// <summary>Claude's own words about the open prompt, if it gave any (AI monitoring's context, #666).</summary>
    internal string? ApprovalMessage => _approvalMessage;

    /// <summary>The tab's CLI runs and its permission prompt waits for the user.</summary>
    public bool AwaitingApproval => _state is TabState.Running && _approvalAt is not null && _closeProgress is null;

    /// <summary>Takes the log's open prompt (null: none); true when it changed.</summary>
    internal bool SetApproval(long? at, string? message)
    {
        if (_approvalAt == at && _approvalMessage == message) return false;
        _approvalAt = at;
        _approvalMessage = at is null ? null : message;
        RaiseApproval();
        return true;
    }

    /// <summary>The tabs the "!" badge stands for: this one, and on a project also its subtabs (as the "?" badge, #249).</summary>
    public IReadOnlyList<TabViewModel> GroupApprovals =>
        (IsProject ? new[] { this }.Concat(_owner.Tabs.Where(t => t.Parent == this)) : [this]).Where(t => t.AwaitingApproval).ToList();
    public bool HasApprovalBadge => GroupApprovals.Count > 0;
    public string ApprovalBadgeText => GroupApprovals.Count is var n && n > 1 ? "!" + n.ToString(CultureInfo.InvariantCulture) : "!";
    /// <summary>The tab a click on the badge goes to: this one when it waits, else the first waiting subtab.</summary>
    internal TabViewModel? ApprovalTarget => GroupApprovals.FirstOrDefault();
    public string ApprovalBadgeTip => GroupApprovals switch
    {
        [] => "",
        [var only] => (only != this ? only.Name.Trim() + ": " : "") + only.ApprovalDetail + "\n" + Loc.Get(only.CanShowTerminal ? "approval.badge.go" : "approval.badge.peek"),
        var all => Loc.FormatCount("approval.badge.tip", all.Count),
    };
    public string ApprovalBadgeName => Loc.Format("approval.badge.name", Name.Trim());

    /// <summary>What waits: claude's own words about the prompt, or the general explanation.</summary>
    internal string ApprovalDetail => _approvalMessage is { Length: > 0 } m ? Loc.Format("tabstate.approval.message", m) : Loc.Get("tabstate.approval.tip");

    internal void RaiseApproval()
    {
        foreach (var n in new[] { nameof(AwaitingApproval), nameof(GroupApprovals), nameof(HasApprovalBadge), nameof(ApprovalBadgeText),
            nameof(ApprovalBadgeTip), nameof(ApprovalBadgeName), nameof(StatusText), nameof(StatusTip), nameof(StatusBrush), nameof(StatusActionName) }) Raise(n);
        RaiseStatusIndicator();
        Parent?.RaiseApproval();
    }
}

public sealed partial class MainViewModel
{
    private readonly HashSet<string> _approvalNotified = [];
    private TabViewModel? _latestApprovalTab;
    /// <summary>The latest notification that opens something was a permission prompt, not a question (#249).</summary>
    private bool _latestAttentionIsApproval;

    /// <summary>
    /// A poll's reading of a tab's permission prompt (#295): shows it, and notifies a new one once, unless it is from before
    /// this BoosterAI started (a recovered tab only shows its badge). The notification's click goes to the tab.
    /// </summary>
    internal void UpdateApproval(TabViewModel row, string id, TabState state, TabLog? log)
    {
        var at = state == TabState.Running ? log?.ApprovalAt : null;
        row.SetApproval(at, log?.ApprovalMessage);
        if (at is not { } approvalAt || approvalAt < ChannelNotifyAfter) return;
        if (!_approvalNotified.Add((row.Session?.Directory ?? "") + "/" + id + "/" + approvalAt.ToString(CultureInfo.InvariantCulture))) return;
        MonitorEvent();
        _latestApprovalTab = row;
        _latestAttentionIsApproval = true;
        ClearDoneTarget();
        if (_cfg.Notifications && _cfg.ApprovalNotifications)
            ShowNotification(Loc.Format("notify.approval", row.Name.Trim()), log?.ApprovalMessage ?? Loc.Get("tabstate.approval.tip"), true);
    }

    /// <summary>A question was notified after the latest permission prompt: a notification's click opens it.</summary>
    private void QuestionNotified() { _latestAttentionIsApproval = false; ClearDoneTarget(); }

    /// <summary>The tab of the latest "is done" notification (#620), while it is still done and the latest thing a click should open; null otherwise.</summary>
    private TabViewModel? _latestDoneTab;
    private DateTime _latestDoneLaunchedAt;
    private TabSession? _latestDoneSession;
    private string? _latestDoneTrackId;
    private DateTimeOffset _latestDoneAt;
    private bool _latestDoneSawIdle;

    /// <summary>Records <paramref name="tab"/> as the click target of a done notification; it replaces an earlier approval or question target.</summary>
    private void DoneNotified(TabViewModel tab, DateTimeOffset? now = null, bool? sawIdle = null)
    {
        ClearDoneTarget();
        _latestDoneTab = tab;
        _latestDoneLaunchedAt = tab.LaunchedAt;
        _latestDoneSession = tab.Session;
        _latestDoneTrackId = tab.TrackId;
        _latestDoneAt = now ?? Clock();
        _latestDoneSawIdle = sawIdle ?? (tab.Activity is not (Activity.Busy or Activity.Working));
        _latestAttentionIsApproval = false;
        tab.PropertyChanged += OnLatestDoneTabPropertyChanged;
    }

    private void ClearDoneTarget()
    {
        if (_latestDoneTab is { } prev) prev.PropertyChanged -= OnLatestDoneTabPropertyChanged;
        _latestDoneTab = null;
        _latestDoneSession = null;
        _latestDoneTrackId = null;
    }

    private void OnLatestDoneTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabViewModel tab || !ReferenceEquals(tab, _latestDoneTab)) return;
        if (e.PropertyName is nameof(TabViewModel.IsRunning) or nameof(TabViewModel.Activity) or nameof(TabViewModel.Restarting)
            or nameof(TabViewModel.PendingRestart) or nameof(TabViewModel.AwaitingApproval) or nameof(TabViewModel.StatusText)
            or nameof(TabViewModel.HasTerminalQuestions))
            ObserveDoneTarget(tab, tab.IsRunning ? TabState.Running : TabState.Closed, tab.Activity, Clock());
    }

    private bool IsDoneTargetValid(TabViewModel tab, TabState state, Activity activity, DateTimeOffset now)
    {
        if (!Tabs.Contains(tab)) return false;
        if (state != TabState.Running || tab.IsClosing || tab.Restarting || tab.PendingRestart || IsClosingAll) return false;
        if (tab.LaunchedAt != _latestDoneLaunchedAt || !ReferenceEquals(tab.Session, _latestDoneSession) || tab.TrackId != _latestDoneTrackId) return false;
        if (tab.AwaitingApproval || tab.OwnQuestions.Count > 0) return false;
        if (_cfg.TabStatusChannel && tab.Channel.Status is { State: AgentState.Working or AgentState.Blocked }) return false;
        if (activity is Activity.Busy or Activity.Working)
            return !_latestDoneSawIdle && now - _latestDoneAt < TabViewModel.StatusMismatchGrace;
        return true;
    }

    private void ObserveDoneTarget(TabViewModel row, TabState state, Activity activity, DateTimeOffset now)
    {
        if (!ReferenceEquals(row, _latestDoneTab)) return;
        if (!IsDoneTargetValid(row, state, activity, now)) { ClearDoneTarget(); return; }
        if (activity is not (Activity.Busy or Activity.Working)) _latestDoneSawIdle = true;
    }

    private void ObserveDoneTargetChannel(TabViewModel row, TabChannelState state)
    {
        if (!ReferenceEquals(row, _latestDoneTab)) return;
        if (row.OwnQuestions.Count > 0 || _cfg.TabStatusChannel && state.Status is { State: AgentState.Working or AgentState.Blocked })
            ClearDoneTarget();
    }

    /// <summary>The tab a click on the latest done notification opens; null when consumed, invalidated or superseded.</summary>
    internal TabViewModel? DoneClickTarget()
    {
        if (_latestDoneTab is not { } tab) return null;
        if (!IsDoneTargetValid(tab, tab.IsRunning ? TabState.Running : TabState.Closed, tab.Activity, Clock()))
        {
            ClearDoneTarget();
            return null;
        }
        return tab;
    }

    /// <summary>Consumes and returns the click target of the latest done notification so a later click on an earlier question still opens it (#627).</summary>
    internal TabViewModel? TakeDoneClickTarget()
    {
        var tab = DoneClickTarget();
        ClearDoneTarget();
        return tab;
    }

    /// <summary>The tab a notification's click goes to: the latest notified permission prompt while it still waits; else null.</summary>
    internal TabViewModel? ApprovalClickTarget() =>
        _latestAttentionIsApproval && _latestApprovalTab is { AwaitingApproval: true } tab && Tabs.Contains(tab) ? tab : null;

    /// <summary>
    /// For --screenshot --fake-approval (#295): the first AI tab runs a turn, the second is idle, and the last claude tab's
    /// permission prompt waits for approval, read through the real log parsing with claude's message from an invented hook
    /// input. Nothing starts; no notification is shown.
    /// </summary>
    internal void ShowSampleApproval()
    {
        ShowNotification = (_, _, _) => { };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var input = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            """{"hook_event_name":"Notification","message":"Claude needs your permission to use Bash","notification_type":"permission_prompt"}"""));
        var waiting = TabLog.Parse($"{now - 60_000} cli-start\n{now - 50_000} busy\n{now - 8_000} approval msg={input}\n");
        var ai = Tabs.Where(t => t.Enabled && t.IsAi).ToList();
        foreach (var (tab, activity) in ai.Zip([Activity.Busy, Activity.Idle]))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: activity);
        }
        if (ai.LastOrDefault(t => t.Llm == "claude") is not { } claude) return;
        claude.LaunchedAs = claude.ToConfig(forLaunch: true);
        claude.SetState(TabState.Running, null, activity: waiting.Activity);
        claude.SetApproval(waiting.ApprovalAt, waiting.ApprovalMessage);
    }
}
