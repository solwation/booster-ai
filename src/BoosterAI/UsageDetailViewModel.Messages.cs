using System.ComponentModel;

namespace BoosterAI;

/// <summary>
/// One message of the agent in the usage detail view (#351): a question with its time, and either its answer or, while it is
/// open, the controls to answer it. An open item wraps the tab's own <see cref="QuestionViewModel"/>, so answering here runs the
/// same code as the main window's question panel (QuestionViewModel.Answer: written once, atomically, then the channel is read again).
/// </summary>
public sealed class AgentMessageItem : Observable
{
    private readonly MainViewModel _owner;

    internal AgentMessageItem(MainViewModel owner, TabQuestion question, QuestionViewModel? open, TabAnswer? answer)
    {
        _owner = owner;
        Question = question;
        Open = open;
        Answer = answer;
    }

    /// <summary>
    /// Follows the open question while the item is shown: an answer that could not be sent says so under it (the tab's own
    /// QuestionViewModel carries the message). Only for items in the list: every reading builds candidates that are dropped (#357).
    /// </summary>
    internal void Follow()
    {
        if (Open is not null) Open.PropertyChanged += OnOpenChanged;
    }

    internal void Unfollow()
    {
        if (Open is not null) Open.PropertyChanged -= OnOpenChanged;
    }

    private void OnOpenChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuestionViewModel.HasMessage)) Raise(nameof(HasMessage));
    }

    internal TabQuestion Question { get; }
    public QuestionViewModel? Open { get; }
    internal TabAnswer? Answer { get; }

    public string Text => Question.Text;
    public bool IsOpen => Open is not null;
    public bool IsAnswered => Answer is not null;
    public bool HasOptions => Open?.HasOptions == true;
    public bool Free => Open?.Free == true;
    public bool HasMessage => Open?.HasMessage == true;
    public IReadOnlyList<QuestionOption> Options => Open?.Options ?? [];

    /// <summary>When it was asked, "för 8 min sedan" or "i dag 14:20".</summary>
    public string Time => HumanTime.Since(DateTimeOffset.FromUnixTimeMilliseconds(Question.At), _owner.Clock());
    public string AnswerText => Answer is { } a ? Loc.Format("usage.detail.messages.answer", a.Text, HumanTime.Since(DateTimeOffset.FromUnixTimeMilliseconds(a.At), _owner.Clock())) : "";
    public string StateText => Loc.Get(IsOpen ? "usage.detail.messages.open" : "usage.detail.messages.answered");
    public string PanelName => Loc.Format("usage.detail.messages.item.name", Text, StateText);

    internal void RefreshTime()
    {
        Raise(nameof(Time));
        Raise(nameof(AnswerText));
    }

    public AnswerResult? SendFreeText() => Open?.SendFreeText();
}

/// <summary>"Meddelanden från agenten" (#351): the tab's latest status-channel status and its questions with answers, newest first.</summary>
public sealed partial class UsageDetailViewModel
{
    /// <summary>The newest questions shown; the events file keeps more.</summary>
    internal const int MaxMessages = 20;

    private List<AgentMessageItem> _messages = [];
    private string _messageKey = "";

    private void StartMessages()
    {
        Tab.ChannelRead += OnChannelRead;
        _messages = BuildMessages(out _messageKey);
        foreach (var m in _messages) m.Follow();
    }

    private void StopMessages()
    {
        Tab.ChannelRead -= OnChannelRead;
        foreach (var m in _messages) m.Unfollow();
    }

    /// <summary>The channel is on for this tab: the setting is on and its CLI runs with a channel.</summary>
    private bool ChannelOn => _owner.TabStatusChannel && Tab.Track is { StatusChannel: true } && Tab.CanAnswerQuestions;

    private AgentStatus? Status => Tab.HasAgentStatus ? Tab.Channel.Status : null;

    public bool HasMessageStatus => Status is not null;
    public bool AgentDone => Tab.AgentDone;
    public bool AgentBlocked => Tab.AgentBlocked;
    public bool AgentWorking => Tab.AgentWorking;
    public bool AgentIdle => Tab.AgentIdle;
    public bool MessageStatusStale => Tab.AgentStatusStale;

    /// <summary>"Klar", "Blockerad", "Arbetar" or "Inaktiv".</summary>
    public string MessageStatusLabel => Status is { } s ? Loc.Get("agent.state." + s.State.ToString().ToLowerInvariant()) : "";
    /// <summary>What the agent said with it, whole (the row cuts it to a line).</summary>
    public string MessageStatusText => Status?.Text.Trim() ?? "";
    public bool HasMessageStatusText => MessageStatusText.Length > 0;
    /// <summary>When it was reported, "för 3 min sedan"; the main window shows the age only once it is stale.</summary>
    public string MessageStatusTime => Status is { } s ? HumanTime.Since(DateTimeOffset.FromUnixTimeMilliseconds(s.At), _owner.Clock()) : "";
    /// <summary>Why a stale status no longer describes the tab (#288), as in its tooltip.</summary>
    public string MessageStatusStaleText => Tab.CurrentStaleness switch
    {
        StatusStaleness.Old => Loc.Format("agent.status.stale.old", TabChannelAgent.StatusReminderMinutes),
        StatusStaleness.NotWorking => Loc.Get("agent.status.stale.idle"),
        StatusStaleness.WorkingAgain => Loc.Get("agent.status.stale.busy"),
        _ => "",
    };
    public bool HasMessageStatusStaleText => MessageStatusStaleText.Length > 0;
    public string MessageStatusName => HasMessageStatus ? Loc.Format("usage.detail.messages.status.name", MessageStatusLabel, MessageStatusText, MessageStatusTime) : "";

    /// <summary>Open and answered questions, the newest first.</summary>
    public IReadOnlyList<AgentMessageItem> Messages => _messages;
    public bool HasMessageQuestions => _messages.Count > 0;

    /// <summary>The explanation when there is nothing to show: no channel, or a channel that has said nothing yet.</summary>
    public string MessagesEmptyText => HasMessageStatus || HasMessageQuestions ? ""
        : !_owner.TabStatusChannel ? Loc.Get("usage.detail.messages.off")
        : !ChannelOn ? Loc.Get("usage.detail.messages.nochannel")
        : Loc.Get("usage.detail.messages.none");
    public bool HasMessagesEmptyText => MessagesEmptyText.Length > 0;

    private List<AgentMessageItem> BuildMessages(out string key)
    {
        var items = new List<AgentMessageItem>();
        if (ChannelOn)
        {
            foreach (var q in Tab.OwnQuestions) items.Add(new AgentMessageItem(_owner, q.Question, q, null));
            foreach (var a in Tab.Channel.Answered) items.Add(new AgentMessageItem(_owner, a.Question, null, a.Answer));
        }
        var sorted = items.OrderByDescending(i => i.Question.At).Take(MaxMessages).ToList();
        key = string.Join('|', sorted.Select(i => $"{i.Question.Id}@{i.Question.At}{(i.IsOpen ? "?" : "!")}"));
        // Keep the item (and its text box, with what was typed) of a question that is still open.
        return [.. sorted.Select(i => i.IsOpen && _messages.FirstOrDefault(m => m.Open == i.Open) is { } kept ? kept : i)];
    }

    private void OnChannelRead()
    {
        var items = BuildMessages(out var key);
        var changed = key != _messageKey;
        if (changed)
        {
            _messageKey = key;
            foreach (var m in _messages.Except(items)) m.Unfollow();
            foreach (var m in items.Except(_messages)) m.Follow();
            _messages = items;
        }
        foreach (var m in _messages) m.RefreshTime();
        foreach (var n in new[] { nameof(HasMessageStatus), nameof(AgentDone), nameof(AgentBlocked), nameof(AgentWorking), nameof(AgentIdle), nameof(MessageStatusStale),
            nameof(MessageStatusLabel), nameof(MessageStatusText), nameof(HasMessageStatusText), nameof(MessageStatusTime), nameof(MessageStatusStaleText),
            nameof(HasMessageStatusStaleText), nameof(MessageStatusName), nameof(MessagesEmptyText), nameof(HasMessagesEmptyText) }) Raise(n);
        if (changed)
        {
            Raise(nameof(Messages));
            Raise(nameof(HasMessageQuestions));
        }
    }
}
