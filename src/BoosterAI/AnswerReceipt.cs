using System.Collections.ObjectModel;

namespace BoosterAI;

/// <summary>A short-lived acknowledgement of a local answer, never a replay from a rejoined tab (#599).</summary>
public sealed class AnswerReceipt : Observable
{
    private enum State { Saved, Waiting, Read, Unconfirmed }

    private readonly TabViewModel _tab;
    private readonly TabTrack? _track;
    private readonly TabQuestion _question;
    private readonly long _answerAt;
    private State _state;
    private long _until;

    internal AnswerReceipt(TabViewModel tab, TabQuestion question, long answerAt, long now)
    {
        _tab = tab;
        _track = tab.Track;
        _question = question;
        _answerAt = answerAt;
        Name = tab.Name.Trim();
        _state = question.Receipt ? State.Waiting : State.Saved;
        _until = now + (question.Receipt ? 6000 : 3000);
    }

    public string Name { get; }
    public bool Read => _state == State.Read;
    public bool Unconfirmed => _state == State.Unconfirmed;
    private string MessageKey => _state switch
    {
        State.Waiting => "question.receipt.waiting",
        State.Read => "question.receipt.read",
        State.Unconfirmed => "question.receipt.unconfirmed",
        _ => "question.receipt.saved",
    };

    public string Message => Loc.Get(MessageKey);
    public string DisplayMessage => _tab.Owner.AnswerReceipts.Count > 1 ? Loc.Get(MessageKey + ".short") : Message;
    internal void RefreshLength() => Raise(nameof(DisplayMessage));

    internal void Observe(TabViewModel tab, long now)
    {
        if (_state is State.Waiting or State.Unconfirmed && tab == _tab && ReferenceEquals(tab.Track, _track)
            && tab.Channel.Answered.Any(a => a.Read && a.Question.Id == _question.Id && a.Question.At == _question.At && a.Answer.At == _answerAt))
            SetState(State.Read, now);
    }

    internal bool Expired(long now)
    {
        if (now < _until) return false;
        if (_state != State.Waiting) return true;
        SetState(State.Unconfirmed, now);
        return false;
    }

    private void SetState(State state, long now)
    {
        _state = state;
        _until = now + 3000;
        Raise(nameof(Read));
        Raise(nameof(Unconfirmed));
        Raise(nameof(Message));
        Raise(nameof(DisplayMessage));
    }
}

public sealed partial class MainViewModel
{
    public ObservableCollection<AnswerReceipt> AnswerReceipts { get; } = [];

    internal event Action<long>? ChannelNoticeTick;

    private void AnswerSaved(TabViewModel tab, TabQuestion question, long answerAt)
    {
        var now = Environment.TickCount64;
        var receipt = new AnswerReceipt(tab, question, answerAt, now);
        receipt.Observe(tab, now); // It may already have been read between writing and refreshing the channel.
        if (AnswerReceipts.Count >= 3) AnswerReceipts.RemoveAt(0);
        AnswerReceipts.Add(receipt);
        if (AnswerReceipts.Count == 2) AnswerReceipts[0].RefreshLength();
    }

    /// <summary>Use the existing two-second tick even when a poll stalls or the tab has closed.</summary>
    internal void AdvanceAnswerReceipts(long now)
    {
        ChannelNoticeTick?.Invoke(now);
        var multiple = AnswerReceipts.Count > 1;
        for (var i = AnswerReceipts.Count - 1; i >= 0; i--)
            if (AnswerReceipts[i].Expired(now)) AnswerReceipts.RemoveAt(i);
        if (multiple && AnswerReceipts.Count == 1) AnswerReceipts[0].RefreshLength();
    }
}
